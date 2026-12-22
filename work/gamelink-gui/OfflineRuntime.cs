using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace GameLink
{
    internal static class OfflineRuntime
    {
        internal const string Version = "159.0.4402.55";
        private const string CabinetHash = "959cd7b6a485455e48c4434c8a91d41d35d2f46412ab4c9a75def82320be3fe4";

        internal const string CabinetName = "WebView2-159.0.4402.55-x64.cab";
        private const string CabinetUrl = "https://msedge.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/23187849-6448-4ddb-a795-f73e2e5381e5/Microsoft.WebView2.FixedVersionRuntime.159.0.4402.55.x64.cab";

        internal static string LocalPackage(string name)
        {
            foreach (string directory in new[] { Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "resources"), AppDomain.CurrentDomain.BaseDirectory })
            {
                string path = Path.Combine(directory, name);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        internal static async Task Acquire(string name, string url, string path, string label, string sha256,
            IProgress<DownloadUpdate> progress, CancellationToken cancellation)
        {
            string local = LocalPackage(name);
            if (local != null)
            {
                try
                {
                    using (var input = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
                        await Copy(input, input.Length, path, "正在校验本地 " + label, sha256, progress, cancellation).ConfigureAwait(false);
                    return;
                }
                catch (InvalidDataException) { if (File.Exists(path)) File.Delete(path); }
            }

            Exception failure = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (File.Exists(path)) File.Delete(path);
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                using (var handler = new HttpClientHandler { UseProxy = attempt == 0 })
                using (var http = new HttpClient(handler))
                {
                    timeout.CancelAfter(TimeSpan.FromMinutes(12));
                    try
                    {
                        progress.Report(new DownloadUpdate { Stage = "正在连接官方服务器，下载 " + label });
                        var headers = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                        using (headers)
                        {
                            headers.CancelAfter(TimeSpan.FromSeconds(18));
                            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headers.Token).ConfigureAwait(false))
                            {
                                response.EnsureSuccessStatusCode();
                                using (timeout.Token.Register(response.Dispose))
                                using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                    await Copy(input, response.Content.Headers.ContentLength ?? 0, path, "正在下载 " + label, sha256, progress, timeout.Token).ConfigureAwait(false);
                            }
                        }
                        return;
                    }
                    catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { failure = new TimeoutException("连接官方服务器或接收文件超时。"); }
                    catch (Exception error) when (error is HttpRequestException || error is IOException || error is ObjectDisposedException || error is InvalidDataException)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        failure = timeout.IsCancellationRequested ? new TimeoutException("连接官方服务器或接收文件超时。", error) : error;
                    }
                }
            }
            throw new IOException("无法准备 " + label + "。请将官方资源文件 " + name + " 放入 EXE 同目录的 resources 文件夹。" + (local != null ? "发现的本地文件未通过校验。" : "") + "\n" + failure?.GetBaseException().Message, failure);
        }

        private static async Task Copy(Stream input, long total, string path, string label, string sha256,
            IProgress<DownloadUpdate> progress, CancellationToken cancellation)
        {
                using (var sha = SHA256.Create())
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
                using (var output = new CryptoStream(file, sha, CryptoStreamMode.Write))
                {
                    var block = new byte[1024 * 1024];
                    var watch = Stopwatch.StartNew();
                    long processed = 0;
                    double reported = -1;
                    progress.Report(new DownloadUpdate { Stage = label, Total = total });
                    while (true)
                    {
                        int count = await input.ReadAsync(block, 0, block.Length, cancellation).ConfigureAwait(false);
                        if (count == 0) break;
                        await output.WriteAsync(block, 0, count, cancellation).ConfigureAwait(false);
                        processed += count;
                        double now = watch.Elapsed.TotalSeconds;
                        if (processed == total || now - reported >= 0.2)
                        {
                            progress.Report(new DownloadUpdate { Stage = label, Bytes = processed, Total = total });
                            reported = now;
                        }
                    }
                    output.FlushFinalBlock();
                    if ((total > 0 && processed != total) || Store.Hex(sha.Hash) != sha256)
                        throw new InvalidDataException("组件未通过 SHA-256 校验。");
                }
        }

        private static string Under(string root, string path)
        {
            string parent = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string absolute = Path.GetFullPath(path);
            if (!absolute.StartsWith(parent, StringComparison.OrdinalIgnoreCase))
                throw new IOException("内置组件的解包路径无效。");
            return absolute;
        }

        private static bool Ready(string folder)
        {
            string marker = Path.Combine(folder, ".gamelink-ready");
            return File.Exists(marker) && File.ReadAllText(marker, Store.Utf8) == CabinetHash &&
                File.Exists(Path.Combine(folder, "msedgewebview2.exe")) && File.Exists(Path.Combine(folder, "msedge.dll"));
        }

        internal static async Task Repair(string root, IProgress<DownloadUpdate> progress)
        {
            string folder = await Prepare(root, progress).ConfigureAwait(false);
            AllowRenderer(folder);
        }

        internal static async Task<string> Prepare(string root, IProgress<DownloadUpdate> progress)
        {
            Directory.CreateDirectory(root);
            string runtime = Under(root, Path.Combine(root, "webview2-fixed-" + Version + "-x64"));
            if (Ready(runtime)) return runtime;

            string staging = Under(root, Path.Combine(root, "webview2-stage-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(staging);
            try
            {
                string cab = Path.Combine(staging, "WebView2.cab");
                string unpacked = Path.Combine(staging, "runtime");
                Directory.CreateDirectory(unpacked);
                await Acquire(CabinetName, CabinetUrl, cab, "WebView2", CabinetHash, progress, CancellationToken.None).ConfigureAwait(false);
                progress.Report(new DownloadUpdate { Stage = "正在解压 WebView2" });
                await Task.Run(() => Expand(cab, unpacked)).ConfigureAwait(false);

                string executable = Directory.EnumerateFiles(unpacked, "msedgewebview2.exe", SearchOption.AllDirectories).SingleOrDefault();
                if (executable == null || (FileVersionInfo.GetVersionInfo(executable).FileVersion ?? "").Trim() != Version)
                    throw new IOException("内置 WebView2 的文件不完整或版本不符。");
                string extracted = Under(staging, Path.GetDirectoryName(executable));
                AllowRenderer(extracted);
                File.WriteAllText(Path.Combine(extracted, ".gamelink-ready"), CabinetHash, Store.Utf8);

                if (Ready(runtime)) return runtime;
                if (Directory.Exists(runtime))
                {
                    string previous = Under(root, Path.Combine(root, "webview2-incomplete-" + Guid.NewGuid().ToString("N")));
                    Directory.Move(runtime, previous);
                }
                Directory.Move(extracted, runtime);
                return runtime;
            }
            finally
            {
                if (Directory.Exists(staging) && (File.GetAttributes(staging) & FileAttributes.ReparsePoint) == 0)
                    Directory.Delete(Under(root, staging), true);
            }
        }

        private static void Expand(string cab, string destination)
        {
            string args = "\"" + cab + "\" -F:* \"" + destination + "\"";
            string systemExpand = Path.Combine(Environment.SystemDirectory, "expand.exe");
            using (var process = Process.Start(new ProcessStartInfo(systemExpand, args) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            }))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(180000)) { process.Kill(); process.WaitForExit(); throw new TimeoutException("解压 WebView2 超时。请检查本机磁盘是否可写。"); }
                Task.WaitAll(output, error);
                if (process.ExitCode != 0) throw new IOException("无法解压内置 WebView2。请检查系统盘剩余空间。");
            }
        }

        private static void AllowRenderer(string folder)
        {
            // Fixed runtimes need these read/execute grants for the sandboxed renderer on Windows 10.
            var directory = new DirectoryInfo(folder);
            DirectorySecurity rules = directory.GetAccessControl();
            foreach (string packageSid in new[] { "S-1-15-2-1", "S-1-15-2-2" })
                rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(packageSid), FileSystemRights.ReadAndExecute,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(rules);
        }
    }
}
