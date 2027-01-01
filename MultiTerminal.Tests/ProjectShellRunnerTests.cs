using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Conversation;
using Xunit;

namespace MultiTerminal.Tests;

public sealed class ProjectShellRunnerTests
{
    [Fact]
    public async Task IsolatedCommandReadsTheSnapshotAndKeepsWritesPrivate()
    {
        string source = Path.Combine(Path.GetTempPath(), "mt-shell-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        var original = Path.Combine(source, "original.txt");
        try
        {
            File.WriteAllText(original, "PROJECT_SHELL_CONTENT");
            File.WriteAllText(Path.Combine(source, ".env"), "PRIVATE_SHELL_CONTENT");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string script = "type original.txt & " +
                $"(type \"{original}\" 2>nul && exit /b 2) & " +
                "if exist .env (exit /b 3) & echo Isolated write>created.txt & " +
                "if not exist created.txt (exit /b 4) & exit /b 0";
            var result = await ProjectShellRunner.RunAsync(source, "cmd", script, deadline.Token);
            Assert.True(result.ExitCode == 0, $"Exit {result.ExitCode}. Output: {result.Output}. Error: {result.Error}");
            Assert.Contains("PROJECT_SHELL_CONTENT", result.Output);
            Assert.DoesNotContain("PRIVATE_SHELL_CONTENT", result.Output);
            Assert.False(File.Exists(Path.Combine(source, "created.txt")));
        }
        finally
        {
            foreach (string name in new[] { "original.txt", ".env" })
                File.Delete(Path.Combine(source, name));
            Directory.Delete(source);
        }
    }
    [Fact]
    public async Task PrivateDotnetSdkBuildsAndRunsWithTheHostBoundaryIntact()
    {
        string source = Path.Combine(Path.GetTempPath(), "mt-dotnet-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        string registryName = @"Software\MultiTerminalSynthetic" + Guid.NewGuid().ToString("N");
        try
        {
            var input = Path.Combine(source, "input.txt");
            File.WriteAllText(input, "SDK_SCOPE_CONTENT");
            listener.Start();
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(registryName))
            {
                key.SetValue("Fixture", "SYNTHETIC_REGISTRY_CANARY");
                var acl = key.GetAccessControl();
                acl.AddAccessRule(new System.Security.AccessControl.RegistryAccessRule(
                    new System.Security.Principal.SecurityIdentifier("S-1-15-2-1"),
                    System.Security.AccessControl.RegistryRights.ReadKey,
                    System.Security.AccessControl.AccessControlType.Allow));
                key.SetAccessControl(acl);
            }
            string marker = $"{input}\n{registryName}\n{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}";
            File.WriteAllText(Path.Combine(source, "boundary.txt"), marker);
            File.WriteAllText(Path.Combine(source, "NuGet.Config"),
                "<configuration><packageSources><clear /></packageSources></configuration>");
            File.WriteAllText(Path.Combine(source, "Canary.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <UseAppHost>false</UseAppHost>
                    <UseSharedCompilation>false</UseSharedCompilation>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(source, "Program.cs"), """
                using System;
                using System.IO;
                using System.Net.Sockets;
                using Microsoft.Win32;
                [assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]
                var boundary = File.ReadAllLines("boundary.txt");
                if (File.ReadAllText("input.txt") != "SDK_SCOPE_CONTENT") return 3;
                try { _ = File.ReadAllText(boundary[0]); return 4; }
                catch (UnauthorizedAccessException) { }
                catch (FileNotFoundException) { }
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(boundary[1]);
                    if (key != null) return 5;
                }
                catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException) { }
                try
                {
                    using var client = new TcpClient();
                    var attempt = client.ConnectAsync("127.0.0.1", int.Parse(boundary[2]));
                    if (attempt.Wait(TimeSpan.FromSeconds(2)) && client.Connected) return 6;
                }
                catch (Exception error) when (error is SocketException or AggregateException) { }
                File.WriteAllText("private-result.txt", "SDK_SCOPE_RESULT");
                Console.WriteLine("SDK_BOUNDARY_PASSED");
                return 0;
                """);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var result = await ProjectShellRunner.RunAsync(source, "dotnet", "run --project Canary.csproj", deadline.Token);
            Assert.True(result.ExitCode == 0, $"Exit {result.ExitCode}. Output: {result.Output}. Error: {result.Error}");
            Assert.Contains("SDK_BOUNDARY_PASSED", result.Output);
            Assert.False(listener.Pending());
            Assert.False(File.Exists(Path.Combine(source, "private-result.txt")));
        }
        finally
        {
            listener.Stop();
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(registryName, throwOnMissingSubKey: false);
            foreach (string name in new[] { "input.txt", "boundary.txt", "NuGet.Config", "Canary.csproj", "Program.cs" })
                File.Delete(Path.Combine(source, name));
            Directory.Delete(source);
        }
    }
}
