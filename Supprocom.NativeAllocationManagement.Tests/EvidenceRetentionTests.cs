using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Sockets;

namespace Supprocom.NativeAllocationManagement.Tests;

// .github/ci/retain.sh bundles the CI evidence. Only an exited .NET process's debugger FIFOs and diagnostics
// socket directly under tmp/ may be special entries; links, live endpoints, other special files and reused
// outputs fail. Pid 2147483647 is above every pid_max, so it never belongs to a process.
public sealed class EvidenceRetentionTests
{
    private const string Rejected = "Unexpected special or linked evidence entry: ";
    private const string Active = "A runtime endpoint still has an active process: ";

    [Fact]
    public async Task RetentionKeepsOnlyDeadRuntimeEndpoints()
    {
        string scratch = Path.Combine(Path.GetTempPath(), "nam-retain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            string ordinary = Fixture(scratch, "ordinary");
            await File.WriteAllTextAsync(Path.Combine(ordinary, "ordinary.txt"), "ordinary bytes").ConfigureAwait(true);
            await File.WriteAllTextAsync(Path.Combine(ordinary, ".hidden.txt"), "hidden bytes").ConfigureAwait(true);
            string upload = Path.Combine(scratch, "upload");
            Assert.Equal(string.Empty, await RetainAsync(ordinary, upload).ConfigureAwait(true));
            string[] manifest = await File.ReadAllLinesAsync(Path.Combine(ordinary, "MANIFEST.sha256")).ConfigureAwait(true);
            Assert.Contains(manifest, static line => line.EndsWith("  ./.hidden.txt", StringComparison.Ordinal));
            Assert.Contains(manifest, static line => line.EndsWith("  ./ordinary.txt", StringComparison.Ordinal));
            Assert.Contains("./.hidden.txt", BundleEntries(upload), StringComparer.Ordinal);

            Assert.Equal("Existing retention output must not be overwritten.\n",
                await RetainAsync(ordinary, Path.Combine(scratch, "upload-again")).ConfigureAwait(true));
            string empty = Fixture(scratch, "empty");
            Assert.Equal("Upload must use a new directory outside the evidence.\n", await RetainAsync(empty, upload).ConfigureAwait(true));
            Assert.Equal("Upload must use a new directory outside the evidence.\n",
                await RetainAsync(empty, Path.Combine(empty, "upload")).ConfigureAwait(true));

            string linked = Fixture(scratch, "linked");
            Directory.CreateSymbolicLink(Path.Combine(linked, "link"), ordinary);
            Assert.Equal(Rejected + "link\n", await RetainAsync(linked, Path.Combine(scratch, "upload-linked")).ConfigureAwait(true));
            if (OperatingSystem.IsWindows())
                return; // Windows has no FIFOs or Unix sockets in the evidence.

            string dead = Fixture(scratch, "dead");
            await MakeFifoAsync(Path.Combine(dead, "tmp", "clr-debug-pipe-2147483647-1-in")).ConfigureAwait(true);
            await MakeFifoAsync(Path.Combine(dead, "tmp", "clr-debug-pipe-2147483647-1-out")).ConfigureAwait(true);
            using (Socket socket = Bind(Path.Combine(dead, "tmp"), "dotnet-diagnostic-2147483647-117072-socket"))
            {
                Assert.Equal(string.Empty, await RetainAsync(dead, Path.Combine(scratch, "upload-dead")).ConfigureAwait(true));
            }

            Assert.True(File.Exists(Path.Combine(dead, "tmp", "clr-debug-pipe-2147483647-1-in")));
            Assert.DoesNotContain(await File.ReadAllLinesAsync(Path.Combine(dead, "MANIFEST.sha256")).ConfigureAwait(true),
                static line => line.Contains("/tmp/", StringComparison.Ordinal));

            string livePipe = Fixture(scratch, "live-pipe");
            string pipeName = $"clr-debug-pipe-{Environment.ProcessId}-1-in";
            await MakeFifoAsync(Path.Combine(livePipe, "tmp", pipeName)).ConfigureAwait(true);
            Assert.Equal(Active + "tmp/" + pipeName + "\n", await RetainAsync(livePipe, Path.Combine(scratch, "upload-live-pipe")).ConfigureAwait(true));
            string liveSocket = Fixture(scratch, "live-socket");
            string socketName = $"dotnet-diagnostic-{Environment.ProcessId}-1-socket";
            using (Socket socket = Bind(Path.Combine(liveSocket, "tmp"), socketName))
            {
                Assert.Equal(Active + "tmp/" + socketName + "\n",
                    await RetainAsync(liveSocket, Path.Combine(scratch, "upload-live-socket")).ConfigureAwait(true));
            }

            // An unknown FIFO, an endpoint name on the wrong file type, and a link that wears an endpoint name.
            string[] unexpected = ["unrecognized.pipe", "dotnet-diagnostic-2147483647-1-socket", "clr-debug-pipe-2147483647-2-in"];
            foreach (string name in unexpected)
            {
                string fixture = Fixture(scratch, "unexpected-" + name);
                string path = Path.Combine(fixture, "tmp", name);
                if (name.StartsWith("clr-", StringComparison.Ordinal))
                    File.CreateSymbolicLink(path, Path.Combine(dead, "tmp", "clr-debug-pipe-2147483647-1-in"));
                else
                    await MakeFifoAsync(path).ConfigureAwait(true);
                Assert.Equal(Rejected + "tmp/" + name + "\n", await RetainAsync(fixture, Path.Combine(scratch, "upload-" + name)).ConfigureAwait(true));
            }
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static string Fixture(string scratch, string name)
    {
        string path = Path.Combine(scratch, name);
        Directory.CreateDirectory(Path.Combine(path, "tmp"));
        return path;
    }

    // Returns standard error; a passing run must print none and exit 0, a rejection must exit 1.
    private static async Task<string> RetainAsync(string evidence, string upload)
    {
        string root = RepositoryTestPaths.Root;
        string commit = (await RunAsync("git", root, "rev-parse", "HEAD").ConfigureAwait(true)).StandardOutput.Trim();
        AllocatorPerformanceRegressionTests.WorkerResult result = await RunAsync(TestBash.Path, root,
            Path.Combine(".github", "ci", "retain.sh"), "linux-x64", evidence, upload, commit).ConfigureAwait(true);
        Assert.Equal(result.StandardError.Length == 0 ? 0 : 1, result.ExitCode);
        return result.StandardError;
    }

    private static async Task MakeFifoAsync(string path)
        => Assert.Equal(0, (await RunAsync("mkfifo", Path.GetDirectoryName(path)!, path).ConfigureAwait(true)).ExitCode);

    private static Task<AllocatorPerformanceRegressionTests.WorkerResult> RunAsync(string file, string directory, params string[] arguments)
    {
        ProcessStartInfo start = new(file) { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        return AllocatorPerformanceRegressionTests.RunWorkerProcessAsync(start, file, file, retain: false, 60_000, static _ => { });
    }

    // Binds through a short link: a socket path is limited to about 100 bytes.
    private static Socket Bind(string directory, string name)
    {
        string link = Path.Combine("/tmp", "nam-" + Guid.NewGuid().ToString("N"));
        Directory.CreateSymbolicLink(link, directory);
        try
        {
            Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(Path.Combine(link, name)));
            return socket;
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    private static List<string> BundleEntries(string upload)
    {
        using FileStream file = File.OpenRead(Path.Combine(upload, "nam-linux-x64.tar.gz"));
        using GZipStream gzip = new(file, CompressionMode.Decompress);
        using TarReader reader = new(gzip);
        List<string> names = [];
        while (reader.GetNextEntry() is { } entry)
            names.Add(entry.Name);
        return names;
    }
}
