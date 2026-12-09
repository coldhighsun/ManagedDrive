using BenchmarkDotNet.Attributes;

namespace ManagedDrive.Benchmarks;

/// <summary>
/// Compares threads reading one shared file with threads each reading their own file on a mounted
/// RAM disk. Reads bypass the OS page cache so every one reaches the file system, which makes the
/// gap between the two cases the cost of per-file serialization.
/// </summary>
/// <remarks>
/// Every thread reads <see cref="FileBytes"/> once per invocation, so the aggregate throughput is
/// <c>Threads * FileBytes / Mean</c>.
/// </remarks>
[SimpleJob(warmupCount: 3, iterationCount: 10)]
[MinColumn, MaxColumn]
public class SameFileReadBenchmarks
{
    /// <summary>
    /// Capacity of the benchmark disk, large enough for one file per thread.
    /// </summary>
    private const ulong CapacityBytes = 1024UL * 1024 * 1024;

    /// <summary>
    /// Size of each source file.
    /// </summary>
    private const int FileBytes = 64 * 1024 * 1024;

    /// <summary>
    /// Offsets of every block in a file, in ascending order.
    /// </summary>
    private long[] _offsets = null!;

    /// <summary>
    /// The path each thread reads, indexed by thread number.
    /// </summary>
    private string[] _paths = null!;

    /// <summary>
    /// The mounted RAM disk.
    /// </summary>
    private RamDisk _ramDisk = null!;

    /// <summary>
    /// Size of each read, in bytes.
    /// </summary>
    [Params(4 * 1024, 1024 * 1024)]
    public int BlockBytes { get; set; }

    /// <summary>
    /// Whether all threads read the same file.
    /// </summary>
    [Params(true, false)]
    public bool SharedFile { get; set; }

    /// <summary>
    /// Number of reading threads.
    /// </summary>
    [Params(1, 4, 8)]
    public int Threads { get; set; }

    /// <summary>
    /// Disposes the RAM disk.
    /// </summary>
    [GlobalCleanup]
    public void Cleanup() => _ramDisk.Dispose();

    /// <summary>
    /// Reads the whole target file on every thread.
    /// </summary>
    [Benchmark(Description = "Unbuffered read")]
    public void Read()
    {
        var threads = new Thread[Threads];
        for (var t = 0; t < threads.Length; t++)
        {
            var path = _paths[t];
            threads[t] = new Thread(() => UnbufferedIo.ReadBlocksAt(path, _offsets, BlockBytes));
            threads[t].Start();
        }

        foreach (var thread in threads)
        {
            thread.Join();
        }
    }

    /// <summary>
    /// Mounts the RAM disk and writes the source files.
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        var mountPoint = DriveLetterHelper.FindFreeMountPoint();
        _ramDisk = RamDisk.Create(new()
        {
            CapacityBytes = CapacityBytes,
            MountPoint = mountPoint,
            VolumeLabel = "SameFileBench",
        });

        var data = new byte[FileBytes];
        new Random(11).NextBytes(data);

        _paths = new string[Threads];
        for (var t = 0; t < Threads; t++)
        {
            _paths[t] = Path.Combine(mountPoint + @"\", SharedFile ? "shared.dat" : $"file-{t}.dat");
            if (!File.Exists(_paths[t]))
            {
                File.WriteAllBytes(_paths[t], data);
            }
        }

        _offsets = new long[FileBytes / BlockBytes];
        for (var i = 0; i < _offsets.Length; i++)
        {
            _offsets[i] = (long)i * BlockBytes;
        }
    }
}
