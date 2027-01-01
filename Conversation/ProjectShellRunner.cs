using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Terminal;

namespace MultiTerminal.Conversation
{
    internal sealed record ProjectShellResult(int ExitCode, string Output, string Error, bool Truncated);

    internal static class ProjectShellRunner
    {
        private const uint Suspended = 0x00000004;
        private const uint NoWindow = 0x08000000;
        private const int UseStdHandles = 0x00000100;
        private const int SecurityCapabilitiesAttribute = 0x00020009;
        private const int HandleListAttribute = 0x00020002;
        private const int ApplicationPackagesPolicyAttribute = 0x0002000f;
        private const int OptOutOfAllApplicationPackages = 1;
        private const int OutputLimit = 32 * 1024;

        internal static async Task<ProjectShellResult> RunAsync(string source, string shell, string script,
            CancellationToken cancellationToken)
        {
            if (shell is not ("cmd" or "dotnet") || string.IsNullOrWhiteSpace(script) ||
                script.Length > 10000 || script.Contains('\0') ||
                script.AsSpan().IndexOfAny('\r', '\n') >= 0)
                throw new ArgumentException("Supply a single cmd command or a dotnet argument line of 1–10,000 characters.");
            cancellationToken.ThrowIfCancellationRequested();

            // Windows gives this unique package its own storage and access token. Existing project ACLs stay intact.
            string profile = "MultiTerminal.Command." + Guid.NewGuid().ToString("N");
            Marshal.ThrowExceptionForHR(CreateAppContainerProfile(profile, "MultiTerminal command", "Temporary project command", IntPtr.Zero, 0, out var sid));
            try
            {
                string local = ContainerStorage(profile, new SecurityIdentifier(sid).Value);
                string workspace = Path.Combine(local, "Workspace");
                string temp = Path.Combine(local, "Temp");
                Directory.CreateDirectory(workspace);
                Directory.CreateDirectory(temp);
                ProjectShellSnapshot.Create(source, workspace, cancellationToken);

                string dotnet = shell == "dotnet" ? ProjectShellDotnetSdk.Stage(local, cancellationToken) : null;
                return await RunProcessAsync(sid, local, workspace, temp, dotnet, script, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                FreeSid(sid);
                int outcome = DeleteAppContainerProfile(profile);
                if (outcome < 0)
                    Trace.TraceWarning("Could not remove a temporary MultiTerminal command profile ({0:X8}).", outcome);
            }
        }

        private static string ContainerStorage(string profile, string sid)
        {
            Marshal.ThrowExceptionForHR(GetAppContainerFolderPath(sid, out var value));
            try
            {
                string local = Path.GetFullPath(Marshal.PtrToStringUni(value));
                string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Packages", profile, "AC");
                // Avoid ever staging source in a pre-existing or unrelated local directory.
                if (!string.Equals(local, expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Windows returned unexpected AppContainer storage.");
                return local;
            }
            finally
            {
                Marshal.FreeCoTaskMem(value);
            }
        }

        private static async Task<ProjectShellResult> RunProcessAsync(IntPtr sid, string local, string work,
            string temp, string dotnet, string script, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            using var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            using var job = ProcessHandle(JobWithCleanup());
            string system = Environment.SystemDirectory;
            string windows = Path.GetDirectoryName(system);
            string cmd = Path.Combine(system, "cmd.exe");
            string executable = dotnet ?? cmd;
            string commandLine = dotnet == null ? $"\"{cmd}\" /d /s /c \"{script}\""
                : $"\"{dotnet}\" {script}";

            // Construct a fresh environment. Broker identity, provider keys and user login data never reach the child.
            var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ComSpec"] = cmd, ["DOTNET_CLI_HOME"] = local, ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                ["HOME"] = local, ["LOCALAPPDATA"] = local, ["APPDATA"] = local, ["USERPROFILE"] = local,
                ["Path"] = system, ["SystemRoot"] = windows, ["TEMP"] = temp, ["TMP"] = temp, ["windir"] = windows
            };
            if (dotnet != null)
            {
                string sdkRoot = Path.GetDirectoryName(dotnet);
                values["Path"] = sdkRoot + ";" + system;
                values["DOTNET_ROOT"] = sdkRoot;
                values["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
                values["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
                values["MSBUILDDISABLENODEREUSE"] = "1";
                values["ProgramData"] = local;
                values["ProgramFiles"] = sdkRoot;
                values["ProgramFiles(x86)"] = sdkRoot;
                values["ProgramW6432"] = sdkRoot;
            }
            string environment = string.Join("\0", values.Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";
            IntPtr[] handles = [input.ClientSafePipeHandle.DangerousGetHandle(), output.ClientSafePipeHandle.DangerousGetHandle(),
                error.ClientSafePipeHandle.DangerousGetHandle()];
            var startup = new NativeMethods.STARTUPINFOEX
            {
                StartupInfo = new NativeMethods.STARTUPINFO
                {
                    cb = Marshal.SizeOf<NativeMethods.STARTUPINFOEX>(), dwFlags = UseStdHandles,
                    hStdInput = handles[0], hStdOutput = handles[1], hStdError = handles[2]
                }
            };
            var native = StartSuspended(sid, handles, executable, commandLine, environment, work, startup, dotnet != null);
            using var child = ProcessHandle(native.hProcess);
            using var thread = ProcessHandle(native.hThread);
            try
            {
                // Assign the job before resuming so background child processes cannot outlive the command.
                if (!NativeMethods.AssignProcessToJobObject(job.DangerousGetHandle(), native.hProcess))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                input.DisposeLocalCopyOfClientHandle();
                output.DisposeLocalCopyOfClientHandle();
                error.DisposeLocalCopyOfClientHandle();
                input.Dispose(); // No interactive input is forwarded.
                using var process = Process.GetProcessById(native.dwProcessId);
                var standardOutput = DrainAsync(output);
                var standardError = DrainAsync(error);
                try
                {
                    if (ResumeThread(native.hThread) == uint.MaxValue)
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    job.Dispose();
                }
                var stdout = await standardOutput.ConfigureAwait(false);
                var stderr = await standardError.ConfigureAwait(false);
                return new ProjectShellResult(process.ExitCode, stdout.Text, stderr.Text, stdout.Truncated || stderr.Truncated);
            }
            catch
            {
                NativeMethods.TerminateProcess(native.hProcess, 1);
                NativeMethods.WaitForSingleObject(native.hProcess, 3000);
                throw;
            }
        }

        private static NativeMethods.PROCESS_INFORMATION StartSuspended(IntPtr sid, IntPtr[] handles,
            string executable, string command, string environment, string folder, NativeMethods.STARTUPINFOEX startup, bool dotnet)
        {
            IntPtr length = IntPtr.Zero;
            NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 3, 0, ref length);
            IntPtr list = Marshal.AllocHGlobal(length);
            IntPtr capabilities = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityCapabilities>());
            IntPtr handleList = Marshal.AllocHGlobal(IntPtr.Size * handles.Length);
            IntPtr block = Marshal.StringToHGlobalUni(environment);
            IntPtr policy = Marshal.AllocHGlobal(sizeof(int));
            bool initialized = false;
            IntPtr capabilityList = IntPtr.Zero, capabilitySids = IntPtr.Zero, groupSids = IntPtr.Zero;
            uint capabilityCount = 0, groupCount = 0;
            try
            {
                initialized = NativeMethods.InitializeProcThreadAttributeList(list, 3, 0, ref length);
                if (!initialized) throw new Win32Exception(Marshal.GetLastWin32Error());
                // .NET uses the Windows time-zone database at startup. Neither launch grants COM or networking.
                if (dotnet)
                {
                    if (!DeriveCapabilitySidsFromName("registryRead", out groupSids, out groupCount,
                            out capabilitySids, out capabilityCount))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    if (capabilityCount != 1)
                        throw new InvalidOperationException("Unexpected Windows registry-read capability.");
                    capabilityList = Marshal.AllocHGlobal(Marshal.SizeOf<SidAndAttributes>());
                    Marshal.StructureToPtr(new SidAndAttributes { Sid = Marshal.ReadIntPtr(capabilitySids), Attributes = 4 },
                        capabilityList, false);
                }
                Marshal.StructureToPtr(new SecurityCapabilities
                {
                    AppContainerSid = sid, Capabilities = capabilityList, Count = capabilityCount
                }, capabilities, false);
                Marshal.Copy(handles, 0, handleList, handles.Length);
                // Exclude the broad All Application Packages rights as well as inherited environment and handles.
                Marshal.WriteInt32(policy, OptOutOfAllApplicationPackages);
                if (!NativeMethods.UpdateProcThreadAttribute(list, 0, (IntPtr)SecurityCapabilitiesAttribute, capabilities,
                        (IntPtr)Marshal.SizeOf<SecurityCapabilities>(), IntPtr.Zero, IntPtr.Zero)
                    || !NativeMethods.UpdateProcThreadAttribute(list, 0, (IntPtr)HandleListAttribute, handleList,
                        (IntPtr)(IntPtr.Size * handles.Length), IntPtr.Zero, IntPtr.Zero)
                    || !NativeMethods.UpdateProcThreadAttribute(list, 0, (IntPtr)ApplicationPackagesPolicyAttribute, policy,
                        (IntPtr)sizeof(int), IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                startup.lpAttributeList = list;
                uint flags = Suspended | NoWindow | NativeMethods.EXTENDED_STARTUPINFO_PRESENT | NativeMethods.CREATE_UNICODE_ENVIRONMENT;
                if (!CreateProcessW(executable, new StringBuilder(command), IntPtr.Zero, IntPtr.Zero, true, flags, block,
                        folder, ref startup, out var child))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return child;
            }
            finally
            {
                if (initialized) NativeMethods.DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(list);
                Marshal.FreeHGlobal(capabilities);
                Marshal.FreeHGlobal(handleList);
                Marshal.FreeHGlobal(block);
                Marshal.FreeHGlobal(policy);
                Marshal.FreeHGlobal(capabilityList);
                FreeCapabilitySids(capabilitySids, capabilityCount);
                FreeCapabilitySids(groupSids, groupCount);
            }
        }

        private static void FreeCapabilitySids(IntPtr list, uint count)
        {
            if (list == IntPtr.Zero) return;
            for (int i = 0; i < count; i++)
                LocalFree(Marshal.ReadIntPtr(list, i * IntPtr.Size));
            LocalFree(list);
        }

        private static async Task<(string Text, bool Truncated)> DrainAsync(Stream stream)
        {
            using var contents = new MemoryStream();
            var bytes = new byte[4096];
            bool truncated = false;
            int length;
            while ((length = await stream.ReadAsync(bytes).ConfigureAwait(false)) != 0)
            {
                int retained = Math.Min(length, OutputLimit - (int)contents.Length);
                contents.Write(bytes, 0, retained);
                truncated |= retained < length;
            }
            var result = contents.ToArray();
            try
            {
                return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(result), truncated);
            }
            catch (DecoderFallbackException)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return (Encoding.GetEncoding((int)GetOEMCP()).GetString(result), truncated);
            }
        }

        private static IntPtr JobWithCleanup()
        {
            IntPtr job = NativeMethods.CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            var data = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new NativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            int length = Marshal.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr buffer = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(data, buffer, false);
                if (!NativeMethods.SetInformationJobObject(job, NativeMethods.JobObjectExtendedLimitInformation, buffer, (uint)length))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return job;
            }
            catch
            {
                NativeMethods.CloseHandle(job);
                throw;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static Microsoft.Win32.SafeHandles.SafeFileHandle ProcessHandle(IntPtr handle) => new(handle, ownsHandle: true);

        [StructLayout(LayoutKind.Sequential)]
        private struct SidAndAttributes
        {
            internal IntPtr Sid;
            internal uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityCapabilities
        {
            internal IntPtr AppContainerSid;
            internal IntPtr Capabilities;
            internal uint Count;
            internal uint Reserved;
        }

        [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int CreateAppContainerProfile(string name, string display, string description,
            IntPtr capabilities, uint count, out IntPtr sid);

        [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetAppContainerFolderPath(string sid, out IntPtr path);

        [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int DeleteAppContainerProfile(string name);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern IntPtr FreeSid(IntPtr sid);

        [DllImport("KernelBase.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool DeriveCapabilitySidsFromName(string name, out IntPtr groupSids, out uint groupCount,
            out IntPtr capabilitySids, out uint capabilityCount);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr LocalFree(IntPtr allocation);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint GetOEMCP();

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern uint ResumeThread(IntPtr thread);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CreateProcessW(string executable, StringBuilder command, IntPtr processAttributes,
            IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory,
            ref NativeMethods.STARTUPINFOEX startup, out NativeMethods.PROCESS_INFORMATION child);
    }
}
