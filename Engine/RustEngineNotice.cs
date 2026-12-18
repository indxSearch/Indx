#if INDX_RUST_ENGINE
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Compiled only when the server is built on the Rust core (IndxReferenceMode Rust, the
// INDX_RUST_ENGINE constant). It logs which engine is underneath and can log the engine's live
// counts. The host reads this attribute from the entry assembly by itself.
[assembly: HostingStartup(typeof(IndxServer.Engine.RustEngineNotice))]

namespace IndxServer.Engine;

internal sealed class RustEngineNotice : IHostingStartup
{
    internal const string Line = "Engine: the Rust core (Indx over libindx_ffi), not the C# reference library";

    public void Configure(IWebHostBuilder builder) =>
        builder.ConfigureServices(services =>
        {
            services.AddHostedService<Announcer>();
            // INDX_RUST_DIAGNOSTICS_LOG=<file>: every 30 s a line of the library's live counts, the
            // system allocator's bytes in use and the .NET heap, for the soaks' leak checks.
            if (Environment.GetEnvironmentVariable("INDX_RUST_DIAGNOSTICS_LOG") is { Length: > 0 } path)
                services.AddHostedService(_ => new DiagnosticsLog(path));
        });

    private sealed class DiagnosticsLog(string path) : BackgroundService
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MallocStatistics { public uint BlocksInUse; public nuint SizeInUse; public nuint MaxSizeInUse; public nuint SizeAllocated; }
        [System.Runtime.InteropServices.DllImport("libSystem.dylib")] private static extern void malloc_zone_statistics(IntPtr zone, out MallocStatistics stats);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var live = Indx.Api.NativeDiagnostics.Live();
                    long malloc = 0, blocks = 0;
                    if (OperatingSystem.IsMacOS()) { malloc_zone_statistics(IntPtr.Zero, out var m); malloc = (long)m.SizeInUse; blocks = m.BlocksInUse; }
                    var gi = GC.GetGCMemoryInfo();
                    string line = $"t={clock.Elapsed.TotalSeconds:F0} " + string.Join(" ", live.Select((v, i) => $"{Indx.Api.NativeDiagnostics.Names[i]}={v}"))
                        + $" mallocMB={malloc >> 20} mallocBlocks={blocks} heapMB={gi.HeapSizeBytes >> 20} committedMB={gi.TotalCommittedBytes >> 20}";
                    await File.AppendAllTextAsync(path, line + Environment.NewLine, stoppingToken);
                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception e) { await File.AppendAllTextAsync(path, "error " + e.Message + Environment.NewLine); await Task.Delay(30_000, stoppingToken).ContinueWith(_ => { }); }
            }
        }
    }

    private sealed class Announcer(ILogger<RustEngineNotice> logger, IHostApplicationLifetime lifetime) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            lifetime.ApplicationStarted.Register(() =>
            {
                string library = typeof(Indx.Api.SearchEngine).Assembly.GetName().Name ?? "?";
                logger.LogWarning("{Line} (engine assembly {Assembly})", Line, library);
            });
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
#endif
