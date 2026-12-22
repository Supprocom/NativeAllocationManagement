using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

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

    private const int StateIdle = 0;
    private const int StateActive = 1;
    private const int StateClosed = 2;

    [StructLayout(LayoutKind.Explicit, Size = HeaderBytes)]
    private struct SharedHeader
    {
        // Cache line 0: immutable protocol identity + reset epoch.
        [FieldOffset(0)]
        public ulong Magic;

        [FieldOffset(8)]
        public uint Version;

        [FieldOffset(12)]
        public uint Epoch;

        [FieldOffset(16)]
        public ulong CapacityBytes;

        // Cache line 1: producer-owned cursor & liveness.
        [FieldOffset(64)]
        public ulong WritePos;

        [FieldOffset(72)]
        public long ProducerHeartbeatMs;

        [FieldOffset(80)]
        public int ProducerPid;

        [FieldOffset(84)]
        public int ProducerState;

        // Cache line 2: consumer-owned cursor & liveness.
        [FieldOffset(128)]
        public ulong ReadPos;

        [FieldOffset(136)]
        public long ConsumerHeartbeatMs;

        [FieldOffset(144)]
        public int ConsumerPid;

        [FieldOffset(148)]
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
    private readonly int _selfPid;

    // Linux / portable MemoryMappedFile backing (built on Item 1's NativeSegment.Borrow).
    private readonly MemoryMappedFile? _mmf;
    private readonly MemoryMappedViewAccessor? _accessor;
    private readonly NativeSegment? _segment;

    // Windows current-user DACL named mapping handles when running on Windows.
    private IntPtr _winMapHandle;
    private void* _winViewPtr;

    private SharedHeader* _header;
    private byte* _data;
    private uint _observedEpoch;
    private ulong _pendingReadNext;
    private bool _hasPendingRead;
    private uint _heartbeatCounter;
    private int _disposed;

    private NativeSharedRing(
        string name,
        ulong capacity,
        bool isProducer,
        MemoryMappedFile? mmf,
        MemoryMappedViewAccessor? accessor,
        NativeSegment? segment,
        IntPtr winMapHandle,
        void* winViewPtr,
        byte* basePtr)
    {
        _name = name;
        _capacity = capacity;
        _mask = capacity - 1UL;
        // A frame (8-byte header included) of at most half the ring fits an empty ring at every cursor
        // offset; a longer one can need the skipped tail plus itself to exceed the capacity.
        _maxMessageBytes = (int)(capacity >> 1) - sizeof(FrameHeader);
        _isProducer = isProducer;
        _selfPid = Environment.ProcessId;
        _mmf = mmf;
        _accessor = accessor;
        _segment = segment;
        _winMapHandle = winMapHandle;
        _winViewPtr = winViewPtr;
        _header = (SharedHeader*)basePtr;
        _data = basePtr + HeaderBytes;
        _observedEpoch = Volatile.Read(ref _header->Epoch);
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
        if (OperatingSystem.IsWindows())
        {
            return CreateWindows(name, pow2Cap, totalBytes);
        }

        return CreateUnix(name, pow2Cap, totalBytes);
    }

    /// <summary>[wording: Open]</summary>
    public static NativeSharedRing Open(string name)
    {
        ValidateRingName(name);
        if (OperatingSystem.IsWindows())
        {
            return OpenWindows(name);
        }

        return OpenUnix(name);
    }

    /// <summary>[wording: Delete]</summary>
    public static bool Delete(string name)
    {
        ValidateRingName(name);
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        string path = GetUnixShmPath(name);
        if (!File.Exists(path))
        {
            return false;
        }

        VerifyUnixFileOwnershipAndPermissions(path);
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

        if ((++_heartbeatCounter & 255u) == 0)
        {
            Volatile.Write(ref h->ProducerHeartbeatMs, Environment.TickCount64);
        }

        Volatile.Write(ref h->WritePos, writePos + frameBytes);
        return true;
    }

    /// <summary>[wording: Write]</summary>
    public void Write(scoped ReadOnlySpan<byte> message)
    {
        if (TryWrite(message))
        {
            return;
        }

        WriteSpinWait(message);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteSpinWait(scoped ReadOnlySpan<byte> message)
    {
        SpinWait spinner = default;
        int checks = 0;
        while (true)
        {
            if (TryWrite(message))
            {
                return;
            }

            if ((++checks & 1023) == 0)
            {
                Volatile.Write(ref _header->ProducerHeartbeatMs, Environment.TickCount64);
                if (IsPeerCrashed(TimeSpan.Zero))
                {
                    throw new IOException("Cannot write to a full NativeSharedRing because the consumer process terminated.");
                }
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
        uint epoch = ValidateHeaderCore(h);
        if (epoch != _observedEpoch)
        {
            _hasPendingRead = false;
            _observedEpoch = epoch;
        }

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

        if ((++_heartbeatCounter & 255u) == 0)
        {
            Volatile.Write(ref h->ConsumerHeartbeatMs, Environment.TickCount64);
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

    /// <summary>[wording: Heartbeat]</summary>
    public void Heartbeat()
    {
        ThrowIfDisposed();
        ValidateHeaderCore(_header);
        long now = Environment.TickCount64;
        if (_isProducer)
        {
            Volatile.Write(ref _header->ProducerHeartbeatMs, now);
        }
        else
        {
            Volatile.Write(ref _header->ConsumerHeartbeatMs, now);
        }
    }

    /// <summary>[wording: IsPeerCrashed]</summary>
    public bool IsPeerCrashed(TimeSpan heartbeatTimeout)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfLessThan(heartbeatTimeout, TimeSpan.Zero);
        SharedHeader* h = _header;
        ValidateHeaderCore(h);

        int peerState = _isProducer
            ? Volatile.Read(ref h->ConsumerState)
            : Volatile.Read(ref h->ProducerState);
        if (peerState != StateActive)
        {
            return false;
        }

        int peerPid = _isProducer
            ? Volatile.Read(ref h->ConsumerPid)
            : Volatile.Read(ref h->ProducerPid);
        if (peerPid == 0)
        {
            // An endpoint writes its PID before it turns active and clears it after it leaves, so
            // this is a peer seen halfway through either step, not a dead one.
            return false;
        }

        if (!IsProcessAlive(peerPid))
        {
            return true;
        }

        if (heartbeatTimeout > TimeSpan.Zero)
        {
            long peerBeat = _isProducer
                ? Volatile.Read(ref h->ConsumerHeartbeatMs)
                : Volatile.Read(ref h->ProducerHeartbeatMs);
            long elapsedMs = Environment.TickCount64 - peerBeat;
            if (elapsedMs > (long)Math.Ceiling(heartbeatTimeout.TotalMilliseconds))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>[wording: ResetAfterPeerCrash]</summary>
    public void ResetAfterPeerCrash(TimeSpan heartbeatTimeout = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfLessThan(heartbeatTimeout, TimeSpan.Zero);
        SharedHeader* h = _header;
        ValidateHeaderCore(h);

        int peerState = _isProducer
            ? Volatile.Read(ref h->ConsumerState)
            : Volatile.Read(ref h->ProducerState);
        if (peerState == StateActive && !IsPeerCrashed(heartbeatTimeout))
        {
            throw new InvalidOperationException("Cannot reset NativeSharedRing while a healthy peer process is still attached.");
        }

        _hasPendingRead = false;
        _pendingReadNext = 0;

        Volatile.Write(ref h->WritePos, 0UL);
        Volatile.Write(ref h->ReadPos, 0UL);
        uint nextEpoch = unchecked(Volatile.Read(ref h->Epoch) + 1u);
        if (nextEpoch == 0)
        {
            nextEpoch = 1u;
        }

        Volatile.Write(ref h->Epoch, nextEpoch);
        _observedEpoch = nextEpoch;

        long now = Environment.TickCount64;
        if (_isProducer)
        {
            Volatile.Write(ref h->ConsumerPid, 0);
            Volatile.Write(ref h->ConsumerHeartbeatMs, 0);
            Volatile.Write(ref h->ConsumerState, StateIdle);
            Volatile.Write(ref h->ProducerHeartbeatMs, now);
        }
        else
        {
            Volatile.Write(ref h->ProducerPid, 0);
            Volatile.Write(ref h->ProducerHeartbeatMs, 0);
            Volatile.Write(ref h->ProducerState, StateIdle);
            Volatile.Write(ref h->ConsumerHeartbeatMs, now);
        }
    }

    /// <summary>[wording: Dispose]</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        SharedHeader* h = _header;
        if (h != null
            && Volatile.Read(ref h->Magic) == ExpectedMagic
            && Volatile.Read(ref h->Version) == ExpectedVersion
            && Volatile.Read(ref h->CapacityBytes) == _capacity)
        {
            // A reset since the read restarted the cursors: the pending position belongs to the old stream.
            if (!_isProducer && _hasPendingRead && Volatile.Read(ref h->Epoch) == _observedEpoch)
            {
                ulong wp = Volatile.Read(ref h->WritePos);
                ulong rp = Volatile.Read(ref h->ReadPos);
                if (_pendingReadNext >= rp && _pendingReadNext <= wp && (_pendingReadNext & 7UL) == 0)
                {
                    Volatile.Write(ref h->ReadPos, _pendingReadNext);
                }
            }

            _hasPendingRead = false;

            if (_isProducer)
            {
                if (Volatile.Read(ref h->ProducerPid) == _selfPid)
                {
                    Volatile.Write(ref h->ProducerState, StateClosed);
                    Volatile.Write(ref h->ProducerPid, 0);
                }
            }
            else
            {
                if (Volatile.Read(ref h->ConsumerPid) == _selfPid)
                {
                    Volatile.Write(ref h->ConsumerState, StateClosed);
                    Volatile.Write(ref h->ConsumerPid, 0);
                }
            }
        }

        _header = null;
        _data = null;

        _segment?.FreeNow();
        _accessor?.Dispose();
        _mmf?.Dispose();

        if (_winViewPtr != null)
        {
            _ = UnmapViewOfFile(_winViewPtr);
            _winViewPtr = null;
        }

        if (_winMapHandle != IntPtr.Zero)
        {
            _ = CloseHandle(_winMapHandle);
            _winMapHandle = IntPtr.Zero;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ComputeTag(int payloadLength) =>
        0x5A5A_3C3Cu ^ ((uint)payloadLength * 0x9E37_79B1u);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ValidateHeaderCore(SharedHeader* h)
    {
        if (Volatile.Read(ref h->Magic) != ExpectedMagic
            || Volatile.Read(ref h->Version) != ExpectedVersion
            || Volatile.Read(ref h->CapacityBytes) != _capacity)
        {
            ThrowCorrupted("Shared ring header magic, protocol version, or capacity was corrupted.");
        }

        uint epoch = Volatile.Read(ref h->Epoch);
        if (epoch == 0)
        {
            ThrowCorrupted("Shared ring header epoch is zero.");
        }

        return epoch;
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
    }

    [UnsupportedOSPlatform("windows")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "FileStream ownership transfers to MemoryMappedFile with leaveOpen: false, and is disposed in catch on failure.")]
    private static NativeSharedRing CreateUnix(string name, ulong capacity, long totalBytes)
    {
        string path = GetUnixShmPath(name);
        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        FileStream stream = new(
            path,
            new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.ReadWrite,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 1,
                UnixCreateMode = OwnerOnly,
            });

        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        NativeSegment? segment = null;
        try
        {
            File.SetUnixFileMode(path, OwnerOnly);
            VerifyUnixFileOwnershipAndPermissions(path);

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

            byte* basePtr = (byte*)segment.Pointer;
            InitializeProducerHeader((SharedHeader*)basePtr, capacity);
            return new NativeSharedRing(name, capacity, isProducer: true, mmf, accessor, segment, IntPtr.Zero, null, basePtr);
        }
        catch
        {
            segment?.FreeNow();
            accessor?.Dispose();
            mmf?.Dispose();
            stream.Dispose();
            throw;
        }
    }

    [UnsupportedOSPlatform("windows")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "FileStream ownership transfers to MemoryMappedFile with leaveOpen: false, and is disposed in catch on failure.")]
    private static NativeSharedRing OpenUnix(string name)
    {
        string path = GetUnixShmPath(name);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Shared ring '{name}' does not exist.", path);
        }

        VerifyUnixFileOwnershipAndPermissions(path);
        FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1,
            FileOptions.None);

        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        NativeSegment? segment = null;
        try
        {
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

            byte* basePtr = (byte*)segment.Pointer;
            ulong capacity = AttachConsumerHeader((SharedHeader*)basePtr, checked((ulong)fileLen));
            return new NativeSharedRing(name, capacity, isProducer: false, mmf, accessor, segment, IntPtr.Zero, null, basePtr);
        }
        catch
        {
            segment?.FreeNow();
            accessor?.Dispose();
            mmf?.Dispose();
            stream.Dispose();
            throw;
        }
    }

    private static void InitializeProducerHeader(SharedHeader* h, ulong capacity)
    {
        if (Volatile.Read(ref h->Magic) == ExpectedMagic)
        {
            // Another version lays out the header differently, so whether it is in use cannot be told.
            uint version = Volatile.Read(ref h->Version);
            if (version != ExpectedVersion)
            {
                ThrowCorrupted($"Existing shared ring has protocol version {version}, not {ExpectedVersion}; delete it before creating it again.");
            }

            int existingState = Volatile.Read(ref h->ProducerState);
            int existingPid = Volatile.Read(ref h->ProducerPid);
            if (existingState == StateActive && existingPid != Environment.ProcessId && IsProcessAlive(existingPid))
            {
                throw new IOException($"Shared ring already has an active producer process (PID {existingPid}).");
            }

            // A live consumer PID keeps the stream, also while that consumer is still attaching.
            if (IsProcessAlive(Volatile.Read(ref h->ConsumerPid)))
            {
                if (Volatile.Read(ref h->CapacityBytes) != capacity)
                {
                    ThrowCorrupted("Existing shared ring header capacity mismatches mapping capacity.");
                }

                Volatile.Write(ref h->ProducerPid, Environment.ProcessId);
                Volatile.Write(ref h->ProducerHeartbeatMs, Environment.TickCount64);
                Volatile.Write(ref h->ProducerState, StateActive);
                return;
            }
        }

        NativeMemory.Clear(h, HeaderBytes);
        h->CapacityBytes = capacity;
        h->Version = ExpectedVersion;
        h->Epoch = 1u;
        h->ProducerPid = Environment.ProcessId;
        h->ProducerHeartbeatMs = Environment.TickCount64;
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

        if (Volatile.Read(ref h->Epoch) == 0)
        {
            ThrowCorrupted("Shared ring header epoch is zero.");
        }

        ulong wp = Volatile.Read(ref h->WritePos);
        ulong rp = Volatile.Read(ref h->ReadPos);
        if (wp < rp || (wp - rp) > capacity || (wp & 7UL) != 0 || (rp & 7UL) != 0)
        {
            ThrowCorrupted("Shared ring initial positions are out of bounds or misaligned.");
        }

        // The PID is the claim: of two processes attaching at once, one wins the exchange and the
        // other then finds a live holder. The state turns active after the PID and heartbeat.
        while (true)
        {
            int holder = Volatile.Read(ref h->ConsumerPid);
            if (holder != Environment.ProcessId && IsProcessAlive(holder))
            {
                throw new IOException($"Shared ring already has an active consumer process (PID {holder}).");
            }

            if (Interlocked.CompareExchange(ref h->ConsumerPid, Environment.ProcessId, holder) == holder)
            {
                break;
            }
        }

        Volatile.Write(ref h->ConsumerHeartbeatMs, Environment.TickCount64);
        Volatile.Write(ref h->ConsumerState, StateActive);
        return capacity;
    }

    private static string GetUnixShmPath(string name)
    {
        uint uid = GetEffectiveUid();
        string baseDir = Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath();
        return Path.Combine(baseDir, $"nam.ring.{uid.ToString(CultureInfo.InvariantCulture)}.{name}");
    }

    [UnsupportedOSPlatform("windows")]
    private static void VerifyUnixFileOwnershipAndPermissions(string path)
    {
        UnixFileMode mode = File.GetUnixFileMode(path);
        const UnixFileMode AllowedMask = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if ((mode & ~AllowedMask) != UnixFileMode.None)
        {
            throw new UnauthorizedAccessException(
                $"Shared ring file '{path}' has unsafe permissions ({mode}); only current-user 0600 permissions are allowed.");
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        if (OperatingSystem.IsLinux())
        {
            if (UnixKill(pid, 0) == 0)
            {
                // On Linux, a zombie child awaiting waitpid still responds 0 to kill(pid, 0); check /proc/<pid>/stat state != 'Z'.
                string statPath = $"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat";
                try
                {
                    if (File.Exists(statPath))
                    {
                        string stat = File.ReadAllText(statPath);
                        int rparen = stat.LastIndexOf(')');
                        if (rparen > 0 && rparen + 2 < stat.Length && stat[rparen + 2] == 'Z')
                        {
                            return false;
                        }
                    }
                }
                catch (IOException)
                {
                }

                return true;
            }

            int err = Marshal.GetLastPInvokeError();
            // EPERM (1) means process exists under another UID; ESRCH (3) means no such process.
            return err == 1;
        }

        if (OperatingSystem.IsWindows())
        {
            const uint Synchronize = 0x0010_0000u;
            IntPtr hProc = OpenProcess(Synchronize, bInheritHandle: false, (uint)pid);
            if (hProc == IntPtr.Zero)
            {
                return Marshal.GetLastPInvokeError() == 5; // ERROR_ACCESS_DENIED => alive
            }

            try
            {
                return WaitForSingleObject(hProc, 0) == 0x0000_0102u; // WAIT_TIMEOUT => still running
            }
            finally
            {
                _ = CloseHandle(hProc);
            }
        }

        try
        {
            using Process p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static NativeSharedRing CreateWindows(string name, ulong capacity, long totalBytes)
    {
        string sid = GetCurrentWindowsSidString();
        string kernelName = $"Local\\nam.ring.{sid}.{name}";
        string sddl = $"D:P(A;;GA;;;{sid})";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1u, out IntPtr sd, out _))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to build current-user security descriptor for NativeSharedRing.");
        }

        IntPtr hMap = IntPtr.Zero;
        void* view = null;
        try
        {
            Win32SecurityAttributes sa = new()
            {
                Length = (uint)sizeof(Win32SecurityAttributes),
                SecurityDescriptor = sd,
                InheritHandle = 0,
            };

            uint high = (uint)((ulong)totalBytes >> 32);
            uint low = (uint)((ulong)totalBytes & 0xFFFF_FFFFUL);
            hMap = CreateFileMappingW(new IntPtr(-1), &sa, 0x04u /* PAGE_READWRITE */, high, low, kernelName);
            if (hMap == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateFileMappingW failed for '{name}'.");
            }

            view = MapViewOfFile(hMap, 0x000F_001Fu /* FILE_MAP_ALL_ACCESS */, 0, 0, (nuint)totalBytes);
            if (view == null)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"MapViewOfFile failed for '{name}'.");
            }

            InitializeProducerHeader((SharedHeader*)view, capacity);
            NativeSharedRing ring = new(name, capacity, isProducer: true, null, null, null, hMap, view, (byte*)view);
            hMap = IntPtr.Zero;
            view = null;
            return ring;
        }
        finally
        {
            if (view != null)
            {
                _ = UnmapViewOfFile(view);
            }

            if (hMap != IntPtr.Zero)
            {
                _ = CloseHandle(hMap);
            }

            if (sd != IntPtr.Zero)
            {
                _ = LocalFree(sd);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static NativeSharedRing OpenWindows(string name)
    {
        string sid = GetCurrentWindowsSidString();
        string kernelName = $"Local\\nam.ring.{sid}.{name}";
        IntPtr hMap = OpenFileMappingW(0x000F_001Fu /* FILE_MAP_ALL_ACCESS */, bInheritHandle: false, kernelName);
        if (hMap == IntPtr.Zero)
        {
            throw new FileNotFoundException($"Shared ring '{name}' does not exist.", kernelName);
        }

        void* view = null;
        try
        {
            view = MapViewOfFile(hMap, 0x000F_001Fu, 0, 0, 0);
            if (view == null)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"MapViewOfFile failed for '{name}'.");
            }

            Win32MemoryBasicInformation mbi = default;
            if (VirtualQuery(view, &mbi, (nuint)sizeof(Win32MemoryBasicInformation)) == 0
                || mbi.RegionSize < (nuint)(HeaderBytes + MinCapacityBytes))
            {
                ThrowCorrupted("Shared ring mapped view size on Windows is smaller than minimum valid size.");
            }

            ulong capacity = AttachConsumerHeader((SharedHeader*)view, mbi.RegionSize);
            NativeSharedRing ring = new(name, capacity, isProducer: false, null, null, null, hMap, view, (byte*)view);
            hMap = IntPtr.Zero;
            view = null;
            return ring;
        }
        finally
        {
            if (view != null)
            {
                _ = UnmapViewOfFile(view);
            }

            if (hMap != IntPtr.Zero)
            {
                _ = CloseHandle(hMap);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string GetCurrentWindowsSidString()
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x0008u /* TOKEN_QUERY */, out IntPtr hToken))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcessToken failed.");
        }

        try
        {
            byte* buf = stackalloc byte[256];
            if (!GetTokenInformation(hToken, 1 /* TokenUser */, buf, 256u, out _))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetTokenInformation(TokenUser) failed.");
            }

            IntPtr sidPtr = *(IntPtr*)buf;
            if (!ConvertSidToStringSidW(sidPtr, out IntPtr strPtr))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "ConvertSidToStringSidW failed.");
            }

            try
            {
                return Marshal.PtrToStringUni(strPtr) ?? throw new InvalidOperationException("Empty user SID string.");
            }
            finally
            {
                _ = LocalFree(strPtr);
            }
        }
        finally
        {
            _ = CloseHandle(hToken);
        }
    }

    private static uint GetEffectiveUid() =>
        OperatingSystem.IsWindows() ? 0u : UnixGetEuid();

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32SecurityAttributes
    {
        public uint Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32MemoryBasicInformation
    {
        public void* BaseAddress;
        public void* AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "geteuid", ExactSpelling = true)]
    private static extern uint UnixGetEuid();

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "kill", ExactSpelling = true, SetLastError = true)]
    private static extern int UnixKill(int pid, int sig);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileMappingW(
        IntPtr hFile,
        Win32SecurityAttributes* lpFileMappingAttributes,
        uint flProtect,
        uint dwMaximumSizeHigh,
        uint dwMaximumSizeLow,
        string lpName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenFileMappingW(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern void* MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh, uint dwFileOffsetLow, nuint dwNumberOfBytesToMap);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnmapViewOfFile(void* lpBaseAddress);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nuint VirtualQuery(void* lpAddress, Win32MemoryBasicInformation* lpBuffer, nuint dwLength);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        void* tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSdRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);
}
