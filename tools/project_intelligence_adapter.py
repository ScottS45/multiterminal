"""Read-only MultiTerminal bridge to an explicitly configured local Continuity installation.

No parser, index refresh, database connection or inference service is introduced.
Transport is one bounded JSON request on stdin and one JSON response on stdout.
"""
import argparse
import ast
import hashlib
import json
import os
import threading
import time
from pathlib import Path
import subprocess
import sys
import tempfile

MAX_BYTES = 220000


def command(root, name, *args):
    script = root / name
    if not script.is_file():
        raise ValueError('Configured local tool is missing: ' + name)
    proc = subprocess.Popen([sys.executable, '-B', str(script), *map(str, args)],
        stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0),
        env=dict(os.environ, PYTHONIOENCODING='utf-8'))
    outputs = [bytearray(), bytearray()]
    exceeded = threading.Event()
    def read(stream, target, limit):
        while True:
            block = stream.read(4096)
            if not block:
                return
            if len(target) + len(block) > limit:
                exceeded.set()
                return
            target.extend(block)
    readers = [threading.Thread(target=read, args=(proc.stdout, outputs[0], MAX_BYTES), daemon=True),
               threading.Thread(target=read, args=(proc.stderr, outputs[1], 16000), daemon=True)]
    for reader in readers:
        reader.start()
    deadline = time.monotonic() + 16
    try:
        while proc.poll() is None:
            if exceeded.is_set() or time.monotonic() >= deadline:
                raise ValueError('Local provider exceeded its output/time bound; no refresh was started')
            time.sleep(0.03)
        for reader in readers:
            reader.join(timeout=1)
        if exceeded.is_set() or any(reader.is_alive() for reader in readers):
            raise ValueError('Local provider exceeded its output bound')
        value = json.loads(outputs[0].decode('utf-8-sig'))
        if not isinstance(value, dict):
            raise ValueError('Local provider returned an invalid object')
        return proc.returncode, value
    finally:
        if proc.poll() is None:
            if os.name == 'nt':
                subprocess.run(['taskkill.exe', '/PID', str(proc.pid), '/T', '/F'], stdout=subprocess.DEVNULL,
                               stderr=subprocess.DEVNULL, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
            if proc.poll() is None:
                proc.kill()
            proc.wait()
        proc.stdout.close()
        proc.stderr.close()


def canonical(value):
    path = Path(value)
    if not path.is_absolute() or str(path).startswith(('\\\\', '//')):
        raise ValueError('An absolute local path is required')
    return str(path.resolve()).casefold()


def verify_scope_root(tool_root, scope, requested_root):
    # Read the installed continuity authority's literal root registry without executing it.
    # Project keywords and a caller-provided scope alone never establish identity.
    tree = ast.parse((tool_root / 'continuity.py').read_text(encoding='utf-8-sig'))
    projects = None
    shared_root = None
    for node in tree.body:
        if not isinstance(node, ast.Assign):
            continue
        names = [target.id for target in node.targets if isinstance(target, ast.Name)]
        if 'PROJECTS' in names:
            projects = ast.literal_eval(node.value)
        if 'TOOLS' in names and isinstance(node.value, ast.Call) and isinstance(node.value.func, ast.Name) and node.value.func.id == 'Path' and len(node.value.args) == 1:
            shared_root = ast.literal_eval(node.value.args[0])
    if scope == 'shared' and shared_root:
        configured_roots = [shared_root]
    elif isinstance(projects, dict) and scope in projects:
        configured_roots = projects[scope].get('roots', [])
    else:
        raise ValueError('Scope is not registered in the installed continuity authority')
    requested = canonical(requested_root)
    roots = [canonical(value) for value in configured_roots]
    if not any(requested == root or requested.startswith(root.rstrip('\\/') + os.sep) for root in roots):
        raise ValueError('Project root does not belong to the requested continuity scope')


def source_path(value, project_root):
    if not value:
        return None
    path = Path(str(value))
    if path.is_absolute() and not str(path).startswith(('\\\\', '//')):
        return str(path)
    candidate = Path(project_root) / path
    return str(candidate.resolve()) if candidate.is_file() else None


def envelope(request, mode):
    caps = ['status', 'search', 'wiki']
    if mode in ('code', 'schema'):
        caps.append('impact')
    return dict(schemaVersion=1, scope=request['scope'], projectRoot=request['projectRoot'],
                provider='continuity-' + mode, status='navigation-only', capabilities=caps,
                freshness={'currentTechnicalAuthority': False}, items=[], relationships=[], warnings=[])


def graph_manifest(root, scope, registry):
    registry = Path(registry) if registry else root / 'graphs' / 'registry.json'
    manifest = Path(json.loads(registry.read_text(encoding='utf-8-sig'))[scope])
    data = json.loads(manifest.read_text(encoding='utf-8-sig'))
    if data.get('project') != scope:
        raise ValueError('Graph manifest scope mismatch')
    return data


def history(root, request, result):
    code, data = command(root, 'intelligence.py', 'retrieve', '--project', request['scope'],
                         '--query', request.get('query') or 'project overview', '--no-semantic')
    if code:
        raise ValueError('Scoped history retrieval is unavailable')
    for row in data.get('historical_passages', []):
        # Original history is provenance, never a verified current technical claim.
        if row.get('project') != request['scope']:
            continue
        result['items'].append(dict(id=row.get('id', ''), title=row.get('evidence_kind', 'History'),
            kind='history', summary=str(row.get('excerpt', ''))[:3500], path=row.get('source_path'),
            evidenceStatus=row.get('evidence_kind', 'historical-unverified'),
            sha256=None))
    context = data.get('context', {})
    maintained = context.get('intelligence', {}).get('records', [])
    # Preserve maintained evidence labels without promoting stored claims to current facts.
    for row in maintained:
        if row.get('project', request['scope']) != request['scope']:
            continue
        source = next(iter(row.get('sources') or []), {})
        result['items'].append(dict(id=str(row.get('id', row.get('recorded', 'maintained'))),
            title=str(row.get('title', row.get('decision', 'Maintained knowledge')))[:400], kind='knowledge',
            summary=str(row.get('content', row.get('reasoning', row.get('decision', ''))))[:3500],
            path=source.get('path'), sha256=source.get('sha256'),
            evidenceStatus='maintained historical record: ' + str(row.get('evidence_status', 'unverified'))))
    result['status'] = 'historical' if result['items'] else 'no-matches'
    result['warnings'].append('History is scoped reference material, not proof of current code, schema or vehicle state.')
    if request['scope'] == 'f150':
        result['warnings'].append('Research only. Use the existing F150 evidence tools and exact selected inputs for measurements; this provider does not infer tuning changes or code dependencies.')


def technical(root, request, result, mode, registry, allow_schema_probe=False):
    lease = None
    if allow_schema_probe:
        # Explicit operator opt-in: this existing gate may observe live SQL metadata.
        code, lease = command(root, 'freshness_runtime.py', 'lease', '--project', request['scope'],
                              '--purpose', 'technical', '--read-only')
        result['freshness'] = lease
        if code or lease.get('allowed') is not True or lease.get('recommendations_allowed') is not True:
            result['status'] = 'blocked'
            result['warnings'].append('Current technical authority is unavailable. No refresh was attempted.')
            return
    data = graph_manifest(root, request['scope'], registry)
    base = ['--project', request['scope']]
    if registry:
        base += ['--registry', str(registry)]
    graphs = [g for g in data.get('graphs', []) if g.get('type') == ('schemagraph' if mode == 'schema' else 'codegraph')]
    if not graphs:
        result['status'] = 'unavailable'
        result['warnings'].append('No graph of the requested type is registered for this project.')
        return
    for graph in graphs:
        graph_name = Path(graph['path']).name
        if mode == 'code':
            operation = request['operation']
            args = [operation, *base, '--graph', graph_name]
            args += ['--symbol', request.get('symbol', ''), '--depth', '2'] if operation == 'impact' else ['--query', request.get('query', '')]
            rc, found = command(root, 'project_graphs.py', *args)
            if rc:
                result['status'] = 'blocked'
                result['freshness'] = {'currentTechnicalAuthority': False, 'native': found}
                result['items'] = []; result['relationships'] = []
                result['warnings'].append('Native code graph rejected the source/artifact generation: ' + str(found.get('error', found.get('status', 'unavailable')))[:1000])
                return
            for group in found.get('results', []):
                for row in group.get('roots' if operation == 'impact' else 'rows', []):
                    result['items'].append(dict(id=graph_name + ':' + str(row['id']), title=row['name'],
                        kind=row['type'], summary='Indexed symbol in ' + graph_name,
                        path=source_path(row.get('file_path'), request['projectRoot']), line=row.get('line_number'), evidenceStatus='source-verified-index'))
                result['relationships'] += [dict(graph=graph_name, **edge) for edge in group.get('incoming_dependencies', [])]
        else:
            operation = request['operation']
            if operation == 'impact':
                sql = ('SELECT r.id,p.name AS parent,c.name AS child,r.description,p.source_file AS parent_source,c.source_file AS child_source '
                       'FROM relationships r JOIN tables p ON p.id=r.parent_table_id JOIN tables c ON c.id=r.child_table_id '
                       'WHERE p.name=? OR c.name=? ORDER BY r.id LIMIT 50')
                params = [request.get('symbol', ''), request.get('symbol', '')]
            else:
                sql = ('SELECT id,name,prefix,driver,description,source_file FROM tables '
                       'WHERE name LIKE ? OR prefix LIKE ? ORDER BY name,id LIMIT 50')
                params = ['%' + request.get('query', '') + '%'] * 2
            rc, found = command(root, 'project_graphs.py', 'query', *base, '--graph', graph_name,
                                '--sql', sql, '--params', json.dumps(params))
            if rc:
                result['status'] = 'blocked'
                result['freshness'] = {'currentTechnicalAuthority': False, 'native': found}
                result['items'] = []; result['relationships'] = []
                result['warnings'].append('Native schema graph rejected the source/artifact generation: ' + str(found.get('error', found.get('status', 'unavailable')))[:1000])
                return
            for row in found.get('results', {}).get('rows', []):
                if operation == 'impact':
                    result['relationships'].append(dict(graph=graph_name, kind='schema-relationship', **row))
                else:
                    result['items'].append(dict(id=graph_name + ':' + str(row['id']), title=row['name'],
                        kind='database-table', summary='; '.join(str(row.get(k) or '') for k in ('prefix', 'driver', 'description')),
                        path=source_path(row.get('source_file'), request['projectRoot']), evidenceStatus='verified-indexed-schema-snapshot'))
    if lease is not None:
        with tempfile.TemporaryDirectory(prefix='mt-lease-') as temp:
            path = Path(temp) / 'lease.json'
            path.write_text(json.dumps(lease), encoding='utf-8')
            rc, checked = command(root, 'freshness_runtime.py', 'revalidate', '--lease-file', path, '--read-only')
        current = checked.get('current', {})
        if rc or checked.get('valid') is not True or current.get('allowed') is not True or current.get('recommendations_allowed') is not True or current.get('project') != request['scope']:
            result['items'] = []
            result['relationships'] = []
            result['status'] = 'blocked'
            result['warnings'].append('Generation changed or became unavailable during the query; results withheld.')
            return
        result['freshness'] = checked
        result['status'] = 'ready'
    else:
        # Native graph gates validate recorded sources/artifacts/inventories without probing live SQL.
        rc, checked = command(root, 'project_graphs.py', 'freshness', *base)
        if rc or checked.get('freshness', {}).get('failure_count', 1) != 0 or graph_manifest(root, request['scope'], registry) != data:
            result['items'] = []
            result['relationships'] = []
            result['status'] = 'blocked'
            result['warnings'].append('Indexed source/artifact generation changed or failed validation.')
            return
        result['freshness'] = {'currentTechnicalAuthority': False, 'validation': 'indexed-source-and-artifact-reference', 'native': checked.get('freshness')}
        result['status'] = 'indexed-reference'
        for item in result['items']:
            item['evidenceStatus'] = 'validated-indexed-reference; current technical recommendations require a scoped native lease'
    result['warnings'].append('Static source/schema relationships do not prove runtime reachability or an unapproved deployed database schema.')


def handle(args, request):
    if request.get('schemaVersion') != 1 or request.get('scope') != args.scope:
        raise ValueError('Explicit provider scope mismatch')
    if canonical(request.get('projectRoot', '')) != canonical(args.project_root):
        raise ValueError('Explicit provider project root mismatch')
    root = Path(args.continuity_root).resolve()
    canonical(str(root))
    verify_scope_root(root, args.scope, request['projectRoot'])
    if request.get('operation') not in ('status', 'search', 'impact', 'wiki'):
        raise ValueError('Unsupported operation')
    result = envelope(request, args.mode)
    result['provider'] = getattr(args, 'provider_id', None) or result['provider']
    if request['operation'] == 'status':
        result['warnings'].append('Capabilities are configured, not a freshness assertion. Status never refreshes graphs or contacts SQL.')
    elif request['operation'] == 'wiki' and args.mode != 'context':
        result['warnings'].append('Wiki display does not run technical leases or contact SQL. Previously queried graph receipts may be included as cached references by the host.')
    elif args.mode == 'context':
        if request['operation'] == 'impact':
            result['status'] = 'unsupported'
            result['warnings'].append('This evidence provider has no code/schema dependency graph.')
        else:
            history(root, request, result)
    else:
        technical(root, request, result, args.mode, args.graph_registry, args.allow_schema_probe)
    result['items'] = result['items'][:min(max(int(request.get('limit', 30)), 1), 100)]
    result['relationships'] = result['relationships'][:200]
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--continuity-root', required=True)
    parser.add_argument('--project-root', required=True)
    parser.add_argument('--scope', required=True)
    parser.add_argument('--mode', choices=('context', 'code', 'schema'), default='context')
    parser.add_argument('--graph-registry')
    parser.add_argument('--provider-id', help='Exact configured provider identity echoed to the host')
    parser.add_argument('--allow-schema-probe', action='store_true', help='Explicit opt-in to full native technical leases, which may read configured live SQL metadata')
    args = parser.parse_args()
    request = {}
    try:
        raw = sys.stdin.buffer.read(32769)
        if len(raw) > 32768:
            raise ValueError('Request exceeds limit')
        request = json.loads(raw.decode('utf-8-sig'))
        result = handle(args, request)
    except (OSError, ValueError, KeyError, TypeError, json.JSONDecodeError) as error:
        result = dict(schemaVersion=1, scope=args.scope, projectRoot=args.project_root,
                      provider=args.provider_id or 'continuity-' + args.mode, status='unavailable', capabilities=[],
                      freshness={'currentTechnicalAuthority': False}, items=[], relationships=[],
                      warnings=[str(error)[:1000]])
    sys.stdout.write(json.dumps(result, ensure_ascii=True))


if __name__ == '__main__':
    main()
