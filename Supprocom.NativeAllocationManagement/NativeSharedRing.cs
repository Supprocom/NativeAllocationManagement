using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeSharedRing summary]</summary>
public sealed unsafe class NativeSharedRing : IDisposable
{
    private const ulong ExpectedMagic = 0x4E41_4D5F_5249_4E47UL; // "NAM_RING"
    private const uint ExpectedVersion = 1u;
    private const int HeaderBytes = 256;
    private const long MinCapacityBytes = 4_096;
    private const long MaxCapacityBytes = 1L << 30;
    private const int WrapSkipPayloadLength = -1;
    private const int ClaimAttempts = 16;
    private const string ProducerClaimSuffix = ".producer";
    private const string ConsumerClaimSuffix = ".consumer";
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // IOException.HResult of an open that another holder's FileShare.None refuses: the Win32 sharing
    // violation, or the raw EWOULDBLOCK of the Unix lock (Linux, then the BSD family).
    private const int SharingViolationWindows = unchecked((int)0x8007_0020);
    private const int WouldBlockLinux = 11;
    private const int WouldBlockBsd = 35;

    private const int StateIdle = 0;
    private const int StateActive = 1;
    private const int StateClosed = 2;

    [StructLayout(LayoutKind.Explicit, Size = HeaderBytes)]
    private struct SharedHeader
    {
        // Cache line 0: immutable protocol identity.
        [FieldOffset(0)]
        public ulong Magic;

        [FieldOffset(8)]
        public uint Version;

        [FieldOffset(16)]
        public ulong CapacityBytes;

        // Cache line 1: producer-owned cursor and state.
        [FieldOffset(64)]
        public ulong WritePos;

        [FieldOffset(72)]
        public int ProducerState;

        // Cache line 2: consumer-owned cursor and state.
        [FieldOffset(128)]
        public ulong ReadPos;

        [FieldOffset(136)]
        public int ConsumerState;
    }

    [StructLayout(LayoutKind.Sequential, Size = 8)]
    private struct FrameHeader
    {
        public int PayloadLength;
        public uint FrameTag;
    }

    private readonly string _name;
    private readonly ulong _capacity;
    private readonly ulong _mask;
    private readonly int _maxMessageBytes;
    private readonly bool _isProducer;
    private readonly string _path;

    // The endpoint's claim: a file held with FileShare.None until Dispose. The OS lets go of it when
    // the process ends, so a claim that cannot be taken is a live endpoint.
    private readonly FileStream _claim;
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _accessor;
    private readonly NativeSegment _segment;

    private SharedHeader* _header;
    private byte* _data;
    private ulong _pendingReadNext;
    private bool _hasPendingRead;
    private int _disposed;

    private NativeSharedRing(
        string name,
        string path,
        ulong capacity,
        bool isProducer,
        FileStream claim,
        MemoryMappedFile mmf,
        MemoryMappedViewAccessor accessor,
        NativeSegment segment)
    {
        _name = name;
        _path = path;
        _capacity = capacity;
        _mask = capacity - 1UL;
        // A frame (8-byte header included) of at most half the ring fits an empty ring at every cursor
        // offset; a longer one can need the skipped tail plus itself to exceed the capacity.
        _maxMessageBytes = (int)(capacity >> 1) - sizeof(FrameHeader);
        _isProducer = isProducer;
        _claim = claim;
        _mmf = mmf;
        _accessor = accessor;
        _segment = segment;
        byte* basePtr = (byte*)segment.Pointer;
        _header = (SharedHeader*)basePtr;
        _data = basePtr + HeaderBytes;
    }

    /// <summary>[wording: Name]</summary>
    public string Name => _name;

    /// <summary>[wording: CapacityBytes]</summary>
    public long CapacityBytes
    {
        get
        {
            ThrowIfDisposed();
            return (long)_capacity;
        }
    }

    /// <summary>[wording: MaxMessageBytes]</summary>
    public int MaxMessageBytes
    {
        get
        {
            ThrowIfDisposed();
            return _maxMessageBytes;
        }
    }

    /// <summary>[wording: IsProducer]</summary>
    public bool IsProducer => _isProducer;

    /// <summary>[wording: IsDisposed]</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>[wording: Create]</summary>
    public static NativeSharedRing Create(string name, long capacityBytes)
    {
        ValidateRingName(name);
        if (capacityBytes <= 0 || capacityBytes > MaxCapacityBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(capacityBytes),
                capacityBytes,
                $"Shared ring capacity must be between 1 and {MaxCapacityBytes} bytes.");
        }

        ulong pow2Cap = BitOperations.RoundUpToPowerOf2((ulong)Math.Max(capacityBytes, MinCapacityBytes));
        long totalBytes = checked(HeaderBytes + (long)pow2Cap);
        return CreateEndpoint(name, pow2Cap, totalBytes);
    }

    /// <summary>[wording: Open]</summary>
    public static NativeSharedRing Open(string name)
    {
        ValidateRingName(name);
        return OpenEndpoint(name);
    }

    /// <summary>[wording: Delete. Removes the ring's data file and returns false when there is none. Throws IOException while an endpoint is attached. The two empty claim files stay: removing them would let a process lock a file that no longer has its name.]</summary>
    public static bool Delete(string name)
    {
        ValidateRingName(name);
        string path = GetRingPath(name);
        if (!File.Exists(path))
        {
            return false;
        }

        const string InUse = "Cannot delete a NativeSharedRing that is in use.";
        using FileStream producer = Claim(path + ProducerClaimSuffix, InUse);
        using FileStream consumer = Claim(path + ConsumerClaimSuffix, InUse);
        VerifyOwnerOnly(path);
        File.Delete(path);
        return true;
    }

    /// <summary>[wording: TryWrite]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryWrite(scoped ReadOnlySpan<byte> message)
    {
        ThrowIfDisposed();
        if (!_isProducer)
        {
            throw new InvalidOperationException("Only the producer endpoint can write to a NativeSharedRing.");
        }

        if (message.Length > _maxMessageBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(message),
                message.Length,
                $"Message length {message.Length} exceeds the ring's maximum message size {_maxMessageBytes}.");
        }

        SharedHeader* h = _header;
        ValidateHeaderCore(h);

        ulong writePos = Volatile.Read(ref h->WritePos);
        ulong readPos = Volatile.Read(ref h->ReadPos);
        ValidatePositions(writePos, readPos);

        ulong alignedPayload = ((ulong)(uint)message.Length + 7UL) & ~7UL;
        ulong frameBytes = 8UL + alignedPayload;
        ulong offset = writePos & _mask;
        ulong tailRemain = _capacity - offset;
        bool needsWrap = tailRemain < frameBytes;
        ulong neededBytes = needsWrap ? (tailRemain + frameBytes) : frameBytes;
        ulong usedBytes = writePos - readPos;
        if (_capacity - usedBytes < neededBytes)
        {
            return false;
        }

        if (needsWrap)
        {
            FrameHeader* skipHdr = (FrameHeader*)(_data + offset);
            skipHdr->PayloadLength = WrapSkipPayloadLength;
            skipHdr->FrameTag = ComputeTag(WrapSkipPayloadLength);
            writePos += tailRemain;
            offset = 0;
        }

        if (!message.IsEmpty)
        {
            message.CopyTo(new Span<byte>(_data + offset + 8, message.Length));
        }

        FrameHeader* msgHdr = (FrameHeader*)(_data + offset);
        msgHdr->PayloadLength = message.Length;
        msgHdr->FrameTag = ComputeTag(message.Length);

        Volatile.Write(ref h->WritePos, writePos + frameBytes);
        return true;
    }

    /// <summary>[wording: Write]</summary>
    public void Write(scoped ReadOnlySpan<byte> message, CancellationToken cancellationToken = default)
    {
        if (TryWrite(message))
        {
            return;
        }

        WriteSpinWait(message, cancellationToken);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteSpinWait(scoped ReadOnlySpan<byte> message, CancellationToken cancellationToken)
    {
        SpinWait spinner = default;
        int checks = 0;
        while (true)
        {
            if (TryWrite(message))
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if ((++checks & 1023) == 0 && IsPeerCrashed())
            {
                throw new IOException("Cannot write to a full NativeSharedRing because the consumer process terminated.");
            }

            if (checks <= 512)
            {
                Thread.SpinWait(4);
            }
            else
            {
                spinner.SpinOnce(sleep1Threshold: -1);
            }
        }
    }

    /// <summary>[wording: TryRead]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryRead(out ReadOnlySpan<byte> message)
    {
        ThrowIfDisposed();
        if (_isProducer)
        {
            throw new InvalidOperationException("Only the consumer endpoint can read from a NativeSharedRing.");
        }

        SharedHeader* h = _header;
        ValidateHeaderCore(h);

        ulong writePos = Volatile.Read(ref h->WritePos);
        ulong readPos = Volatile.Read(ref h->ReadPos);
        ValidatePositions(writePos, readPos);

        if (_hasPendingRead)
        {
            if (_pendingReadNext < readPos || _pendingReadNext > writePos || (_pendingReadNext & 7UL) != 0)
            {
                ThrowCorrupted("Shared ring read cursor moved outside valid bounds.");
            }

            readPos = _pendingReadNext;
            Volatile.Write(ref h->ReadPos, readPos);
            _hasPendingRead = false;
        }

        if (readPos == writePos)
        {
            message = default;
            return false;
        }

        ulong available = writePos - readPos;
        if (available < 8UL)
        {
            ThrowCorrupted("Shared ring contains a truncated 8-byte frame header.");
        }

        ulong offset = readPos & _mask;
        FrameHeader fh = *(FrameHeader*)(_data + offset);
        if (fh.FrameTag != ComputeTag(fh.PayloadLength))
        {
            ThrowCorrupted("Shared ring frame integrity tag mismatch.");
        }

        if (fh.PayloadLength == WrapSkipPayloadLength)
        {
            ulong skip = _capacity - offset;
            if (available < skip)
            {
                ThrowCorrupted("Shared ring wrap-skip marker exceeds available unread bytes.");
            }

            readPos += skip;
            Volatile.Write(ref h->ReadPos, readPos);
            available = writePos - readPos;
            if (available == 0)
            {
                message = default;
                return false;
            }

            if (available < 8UL)
            {
                ThrowCorrupted("Shared ring contains a truncated frame header after wrap.");
            }

            offset = 0;
            fh = *(FrameHeader*)_data;
            if (fh.FrameTag != ComputeTag(fh.PayloadLength))
            {
                ThrowCorrupted("Shared ring frame after wrap has an invalid header.");
            }
        }

        if (fh.PayloadLength < 0 || fh.PayloadLength > _maxMessageBytes)
        {
            ThrowCorrupted($"Shared ring frame payload length {fh.PayloadLength} is out of bounds.");
        }

        ulong alignedPayload = ((ulong)(uint)fh.PayloadLength + 7UL) & ~7UL;
        ulong frameBytes = 8UL + alignedPayload;
        if (offset + frameBytes > _capacity || frameBytes > available)
        {
            ThrowCorrupted("Shared ring frame payload exceeds ring bounds or available bytes.");
        }

        _pendingReadNext = readPos + frameBytes;
        _hasPendingRead = true;
        message = new ReadOnlySpan<byte>(_data + offset + 8, fh.PayloadLength);
        return true;
    }

    /// <summary>[wording: IsPeerCrashed]</summary>
    public bool IsPeerCrashed()
    {
        ThrowIfDisposed();
        SharedHeader* h = _header;
        ValidateHeaderCore(h);
        if (!IsPeerActive(h))
        {
            return false;
        }

        using FileStream? peer = TryClaim(PeerClaimPath);
        // Read again under the claim: a peer that left since the first read turned closed before it
        // released, and none can attach while the claim is ours.
        return peer is not null && IsPeerActive(h);
    }

    /// <summary>[wording: ResetAfterPeerCrash]</summary>
    public void ResetAfterPeerCrash()
    {
        ThrowIfDisposed();
        SharedHeader* h = _header;
        ValidateHeaderCore(h);

        using FileStream peer = TryClaim(PeerClaimPath)
            ?? throw new InvalidOperationException("Cannot reset NativeSharedRing while a peer is attached.");

        _hasPendingRead = false;
        _pendingReadNext = 0;

        Volatile.Write(ref h->WritePos, 0UL);
        Volatile.Write(ref h->ReadPos, 0UL);
        if (_isProducer)
        {
            Volatile.Write(ref h->ConsumerState, StateIdle);
        }
        else
        {
            Volatile.Write(ref h->ProducerState, StateIdle);
        }
    }

    // Drops the claim and nothing else: what the process's end does to the endpoint.
    internal void ReleaseClaimForTest() => _claim.Dispose();

    private string PeerClaimPath => _path + (_isProducer ? ConsumerClaimSuffix : ProducerClaimSuffix);

    private bool IsPeerActive(SharedHeader* h) =>
        (_isProducer ? Volatile.Read(ref h->ConsumerState) : Volatile.Read(ref h->ProducerState)) == StateActive;

    /// <summary>[wording: Dispose]</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // The header is written under the claim only.
        SharedHeader* h = _header;
        if (h != null
            && _claim.CanRead
            && Volatile.Read(ref h->Magic) == ExpectedMagic
            && Volatile.Read(ref h->Version) == ExpectedVersion
            && Volatile.Read(ref h->CapacityBytes) == _capacity)
        {
            if (_isProducer)
            {
                Volatile.Write(ref h->ProducerState, StateClosed);
            }
            else
            {
                if (_hasPendingRead)
                {
                    ulong wp = Volatile.Read(ref h->WritePos);
                    ulong rp = Volatile.Read(ref h->ReadPos);
                    if (_pendingReadNext >= rp && _pendingReadNext <= wp && (_pendingReadNext & 7UL) == 0)
                    {
                        Volatile.Write(ref h->ReadPos, _pendingReadNext);
                    }
                }

                Volatile.Write(ref h->ConsumerState, StateClosed);
            }
        }

        _hasPendingRead = false;
        _header = null;
        _data = null;

        _segment.FreeNow();
        _accessor.Dispose();
        _mmf.Dispose();
        _claim.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ComputeTag(int payloadLength) =>
        0x5A5A_3C3Cu ^ ((uint)payloadLength * 0x9E37_79B1u);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateHeaderCore(SharedHeader* h)
    {
        if (Volatile.Read(ref h->Magic) != ExpectedMagic
            || Volatile.Read(ref h->Version) != ExpectedVersion
            || Volatile.Read(ref h->CapacityBytes) != _capacity)
        {
            ThrowCorrupted("Shared ring header magic, protocol version, or capacity was corrupted.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidatePositions(ulong writePos, ulong readPos)
    {
        if (writePos < readPos
            || (writePos - readPos) > _capacity
            || (writePos & 7UL) != 0
            || (readPos & 7UL) != 0)
        {
            ThrowCorrupted("Shared ring header positions are out of bounds or misaligned.");
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(IsDisposed, this);

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowCorrupted(string message) =>
        throw new InvalidDataException(message);

    private static void ValidateRingName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Length > 128)
        {
            throw new ArgumentException("Shared ring name must be at most 128 characters.", nameof(name));
        }

        foreach (char ch in name)
        {
            bool ok = (ch >= 'a' && ch <= 'z')
                || (ch >= 'A' && ch <= 'Z')
                || (ch >= '0' && ch <= '9')
                || ch is '-' or '_' or '.';
            if (!ok)
            {
                throw new ArgumentException(
                    "Shared ring name may contain only ASCII letters, digits, '.', '-', and '_'.",
                    nameof(name));
            }
        }

        if (string.Equals(name, ".", StringComparison.Ordinal) || string.Equals(name, "..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Shared ring name cannot be '.' or '..'.", nameof(name));
        }

        // Those are another ring's claim files.
        if (name.EndsWith(ProducerClaimSuffix, StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(ConsumerClaimSuffix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Shared ring name cannot end in '{ProducerClaimSuffix}' or '{ConsumerClaimSuffix}'.",
                nameof(name));
        }
    }

    private static string GetRingPath(string name)
    {
        string baseDir = Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath();
        return Path.Combine(baseDir, $"nam.ring.{Environment.UserName}.{name}");
    }

    // Opens or creates a file only the current user may use; Windows has no such mode to set or check.
    private static FileStream OpenOwnerOnly(string path, FileShare share)
    {
        FileStreamOptions options = new()
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = share,
            BufferSize = 1,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OwnerOnly;
        }

        FileStream stream = new(path, options);
        try
        {
            VerifyOwnerOnly(path);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void VerifyOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        UnixFileMode mode = File.GetUnixFileMode(path);
        if ((mode & ~OwnerOnly) != UnixFileMode.None)
        {
            throw new UnauthorizedAccessException(
                $"Shared ring file '{path}' has unsafe permissions ({mode}); only current-user 0600 permissions are allowed.");
        }
    }

    // The held claim, or null while someone else holds it. Any other failure propagates.
    private static FileStream? TryClaim(string path)
    {
        try
        {
            return OpenOwnerOnly(path, FileShare.None);
        }
        catch (IOException exception) when (exception.HResult is SharingViolationWindows or WouldBlockLinux or WouldBlockBsd)
        {
            return null;
        }
    }

    // A peer's probe holds a claim for an instant, so a held claim is tried a few times.
    private static FileStream Claim(string path, string refusal)
    {
        for (int attempt = 1; ; attempt++)
        {
            FileStream? claim = TryClaim(path);
            if (claim is not null)
            {
                RequireExclusion(path, claim);
                return claim;
            }

            if (attempt == ClaimAttempts)
            {
                throw new IOException(refusal);
            }

            if (!Thread.Yield())
            {
                Thread.Sleep(0);
            }
        }
    }

    // A claim that excludes nobody lets endpoints share a role and live peers read as crashed. The
    // Unix lock belongs to an open file description, so where it works a second open of a held claim
    // is refused, also in this process. Disposes the claim when it throws.
    private static void RequireExclusion(string path, FileStream claim)
    {
        try
        {
            using FileStream? second = TryClaim(path);
            if (second is not null)
            {
                throw new NotSupportedException(
                    $"NativeSharedRing needs file locking, which is turned off or not supported on the file system of '{path}'.");
            }
        }
        catch
        {
            claim.Dispose();
            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The ring owns the claim and the mapping; the catch disposes them on failure.")]
    private static NativeSharedRing CreateEndpoint(string name, ulong capacity, long totalBytes)
    {
        string path = GetRingPath(name);
        FileStream claim = Claim(path + ProducerClaimSuffix, "Shared ring already has an active producer.");
        FileStream? stream = null;
        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        NativeSegment? segment = null;
        try
        {
            // Held while the header is set up: no consumer is attached and none can attach.
            using FileStream? noConsumer = TryClaim(path + ConsumerClaimSuffix);
            stream = OpenOwnerOnly(path, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length != 0 && stream.Length != totalBytes)
            {
                throw new IOException(
                    $"Existing shared ring '{name}' has size {stream.Length} bytes, which differs from requested mapping size {totalBytes} bytes.");
            }

            if (stream.Length == 0)
            {
                stream.SetLength(totalBytes);
            }

            mmf = MemoryMappedFile.CreateFromFile(
                stream,
                mapName: null,
                capacity: totalBytes,
                MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None,
                leaveOpen: false);
            accessor = mmf.CreateViewAccessor(0, totalBytes, MemoryMappedFileAccess.ReadWrite);
            segment = NativeSegment.Borrow(accessor.SafeMemoryMappedViewHandle, 0, checked((nuint)totalBytes));

            InitializeProducerHeader((SharedHeader*)segment.Pointer, capacity, consumerAttached: noConsumer is null);
            return new NativeSharedRing(name, path, capacity, isProducer: true, claim, mmf, accessor, segment);
        }
        catch
        {
            segment?.FreeNow();
            accessor?.Dispose();
            mmf?.Dispose();
            stream?.Dispose();
            claim.Dispose();
            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The ring owns the claim and the mapping; the catch disposes them on failure.")]
    private static NativeSharedRing OpenEndpoint(string name)
    {
        string path = GetRingPath(name);
        // Looked for before the claim, so a name that was never created leaves no claim file.
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Shared ring '{name}' does not exist.", path);
        }

        FileStream claim = Claim(path + ConsumerClaimSuffix, "Shared ring already has an active consumer.");
        FileStream? stream = null;
        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        NativeSegment? segment = null;
        try
        {
            VerifyOwnerOnly(path);
            stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1,
                FileOptions.None);
            long fileLen = stream.Length;
            if (fileLen < HeaderBytes + MinCapacityBytes)
            {
                ThrowCorrupted($"Shared ring backing length {fileLen} is smaller than minimum valid size.");
            }

            mmf = MemoryMappedFile.CreateFromFile(
                stream,
                mapName: null,
                capacity: 0,
                MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None,
                leaveOpen: false);
            accessor = mmf.CreateViewAccessor(0, fileLen, MemoryMappedFileAccess.ReadWrite);
            segment = NativeSegment.Borrow(accessor.SafeMemoryMappedViewHandle, 0, checked((nuint)fileLen));

            ulong capacity = AttachConsumerHeader((SharedHeader*)segment.Pointer, checked((ulong)fileLen));
            return new NativeSharedRing(name, path, capacity, isProducer: false, claim, mmf, accessor, segment);
        }
        catch
        {
            segment?.FreeNow();
            accessor?.Dispose();
            mmf?.Dispose();
            stream?.Dispose();
            claim.Dispose();
            throw;
        }
    }

    private static void InitializeProducerHeader(SharedHeader* h, ulong capacity, bool consumerAttached)
    {
        if (Volatile.Read(ref h->Magic) == ExpectedMagic)
        {
            // Another version lays out the header differently, so it is left as it is.
            uint version = Volatile.Read(ref h->Version);
            if (version != ExpectedVersion)
            {
                ThrowCorrupted($"Existing shared ring has protocol version {version}, not {ExpectedVersion}; delete it before creating it again.");
            }

            // An attached consumer keeps its stream.
            if (consumerAttached)
            {
                if (Volatile.Read(ref h->CapacityBytes) != capacity)
                {
                    ThrowCorrupted("Existing shared ring header capacity mismatches mapping capacity.");
                }

                Volatile.Write(ref h->ProducerState, StateActive);
                return;
            }
        }

        NativeMemory.Clear(h, HeaderBytes);
        h->CapacityBytes = capacity;
        h->Version = ExpectedVersion;
        h->ProducerState = StateActive;
        Volatile.Write(ref h->Magic, ExpectedMagic);
    }

    private static ulong AttachConsumerHeader(SharedHeader* h, ulong mappedBytes)
    {
        if (Volatile.Read(ref h->Magic) != ExpectedMagic || Volatile.Read(ref h->Version) != ExpectedVersion)
        {
            ThrowCorrupted("Shared ring header magic or protocol version is invalid.");
        }

        ulong capacity = Volatile.Read(ref h->CapacityBytes);
        if (capacity < (ulong)MinCapacityBytes
            || capacity > (ulong)MaxCapacityBytes
            || !BitOperations.IsPow2(capacity)
            || (ulong)HeaderBytes + capacity > mappedBytes)
        {
            ThrowCorrupted("Shared ring header capacity is invalid or exceeds the mapped region.");
        }

        ulong wp = Volatile.Read(ref h->WritePos);
        ulong rp = Volatile.Read(ref h->ReadPos);
        if (wp < rp || (wp - rp) > capacity || (wp & 7UL) != 0 || (rp & 7UL) != 0)
        {
            ThrowCorrupted("Shared ring initial positions are out of bounds or misaligned.");
        }

        Volatile.Write(ref h->ConsumerState, StateActive);
        return capacity;
    }
}
