using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace UniversalDownloader.Services
{
    public class NativeDownloadRequest
    {
        public string? Url { get; set; }
        public string? Filename { get; set; }
        public string? Cookies { get; set; }
        public string? Referer { get; set; }
        public string? UserAgent { get; set; }
    }

    /// <summary>
    /// Implements Chrome / Edge / Firefox WebExtension Native Messaging Host
    /// and IPC bridge to the running UniversalDownloader instance via Named Pipes.
    /// </summary>
    public static class NativeMessagingHostService
    {
        public const string PipeName = "UniversalDownloader_IPC_Pipe";
        public const string HostId = "com.universaldownloader.native_host";

        /// <summary>
        /// Reads length-prefixed JSON from standard input according to Chrome/Firefox Native Messaging protocol,
        /// sends it to the main running UniversalDownloader instance via Named Pipe,
        /// and writes back length-prefixed JSON response.
        /// </summary>
        public static async Task RunHostStdinBridgeAsync()
        {
            using var stdin = Console.OpenStandardInput();
            using var stdout = Console.OpenStandardOutput();

            byte[] lengthBuffer = new byte[4];

            while (true)
            {
                int bytesRead = await stdin.ReadAsync(lengthBuffer, 0, 4);
                if (bytesRead < 4) break;

                int messageLength = BitConverter.ToInt32(lengthBuffer, 0);
                if (messageLength <= 0 || messageLength > 10 * 1024 * 1024) break; // 10 MB sanity limit

                byte[] messageBuffer = new byte[messageLength];
                int totalRead = 0;
                while (totalRead < messageLength)
                {
                    int r = await stdin.ReadAsync(messageBuffer, totalRead, messageLength - totalRead);
                    if (r <= 0) break;
                    totalRead += r;
                }

                if (totalRead < messageLength) break;

                string json = Encoding.UTF8.GetString(messageBuffer);

                // Forward to main instance via Named Pipe
                bool forwarded = await ForwardToRunningInstanceAsync(json);

                // Write response back to browser
                string responseJson = JsonSerializer.Serialize(new
                {
                    status = forwarded ? "ok" : "app_not_running",
                    received = true
                });

                byte[] respBytes = Encoding.UTF8.GetBytes(responseJson);
                byte[] respLength = BitConverter.GetBytes(respBytes.Length);

                await stdout.WriteAsync(respLength, 0, 4);
                await stdout.WriteAsync(respBytes, 0, respBytes.Length);
                await stdout.FlushAsync();
            }
        }

        private static async Task<bool> ForwardToRunningInstanceAsync(string jsonPayload)
        {
            try
            {
                using var pipeClient = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                await pipeClient.ConnectAsync(1500); // 1.5s timeout

                using var writer = new StreamWriter(pipeClient, Encoding.UTF8);
                await writer.WriteLineAsync(jsonPayload);
                await writer.FlushAsync();
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Background IPC server running in the main application instance,
        /// waiting for downloads sent by the browser native messaging host or CLI.
        /// </summary>
        public static void StartIpcServer(Action<NativeDownloadRequest> onDownloadReceived, CancellationToken ct)
        {
            Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        using var pipeServer = new NamedPipeServerStream(
                            PipeName,
                            PipeDirection.In,
                            NamedPipeServerStream.MaxAllowedServerInstances,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous);

                        await pipeServer.WaitForConnectionAsync(ct);

                        using var reader = new StreamReader(pipeServer, Encoding.UTF8);
                        string? line = await reader.ReadLineAsync(ct);
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            try
                            {
                                var req = JsonSerializer.Deserialize<NativeDownloadRequest>(line, new JsonSerializerOptions
                                {
                                    PropertyNameCaseInsensitive = true
                                });

                                if (req != null && !string.IsNullOrWhiteSpace(req.Url))
                                {
                                    onDownloadReceived(req);
                                }
                            }
                            catch { }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        await Task.Delay(500, ct);
                    }
                }
            }, ct);
        }

        /// <summary>
        /// Registers native messaging manifest JSON for Chrome, Edge, Brave, and Firefox in Windows HKCU registry.
        /// </summary>
        public static void RegisterNativeHostManifest(string? exePath)
        {
            if (!OperatingSystem.IsWindows()) return;

            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                exePath = Environment.ProcessPath ?? Environment.GetCommandLineArgs()[0];
            }
            exePath = Path.GetFullPath(exePath);

            string appDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
            if (string.IsNullOrWhiteSpace(appDir)) appDir = AppContext.BaseDirectory;
            Directory.CreateDirectory(appDir);

            string manifestPath = Path.Combine(appDir, "com.universaldownloader.native_host.json");

            var manifest = new
            {
                name = HostId,
                description = "Universal Downloader Native Messaging Host",
                path = exePath,
                type = "stdio",
                allowed_origins = new[]
                {
                    "chrome-extension://*",
                    "edge-extension://*"
                }
            };

            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

            // Register in Chrome, Edge, Brave
            string[] registryKeys = new[]
            {
                $@"Software\Google\Chrome\NativeMessagingHosts\{HostId}",
                $@"Software\Microsoft\Edge\NativeMessagingHosts\{HostId}",
                $@"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\{HostId}"
            };

            foreach (var keyPath in registryKeys)
            {
                try
                {
                    using var key = Registry.CurrentUser.CreateSubKey(keyPath);
                    key?.SetValue("", manifestPath);
                }
                catch { }
            }

            // Firefox manifest
            string ffManifestPath = Path.Combine(appDir, "com.universaldownloader.native_host.firefox.json");
            var ffManifest = new
            {
                name = HostId,
                description = "Universal Downloader Native Messaging Host",
                path = exePath,
                type = "stdio",
                allowed_extensions = new[]
                {
                    "universaldownloader@astymic.github.io",
                    "prism@fortography.com"
                }
            };

            File.WriteAllText(ffManifestPath, JsonSerializer.Serialize(ffManifest, new JsonSerializerOptions { WriteIndented = true }));

            try
            {
                using var ffKey = Registry.CurrentUser.CreateSubKey($@"Software\Mozilla\NativeMessagingHosts\{HostId}");
                ffKey?.SetValue("", ffManifestPath);
            }
            catch { }
        }
    }
}
