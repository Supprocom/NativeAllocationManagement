using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.SharedContract;

public readonly record struct PressureOutputEvidence(
    string CompleteHash,
    int OpaqueVertexLength,
    int OpaqueIndexLength,
    int OpaqueSliceLength,
    int OpaqueUploadLength,
    int TransparentVertexLength,
    int TransparentIndexLength,
    int TransparentSliceLength,
    int TransparentUploadLength);

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public readonly record struct PressureChunkPlanEntry(
    int ChunkId,
    long LogicalDemandBytes,
    long EstimatedWorkUnits,
    PressureChunkShape Shape);

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public readonly record struct GpuStageShape(
    int Stage160Count,
    int Stage168Count,
    int Stage176Count,
    int Stage192Count,
    int Stage224Count,
    int OpaqueStage160Count,
    int OpaqueStage168Count,
    int OpaqueStage176Count,
    int OpaqueStage192Count,
    int OpaqueStage224Count)
{
    public int TotalPayloadBytes { get; init; }

    public int OpaquePayloadBytes { get; init; }

    public int TransparentPayloadBytes => checked(
        TotalPayloadBytes - OpaquePayloadBytes);

    public int TotalCount => checked(
        Stage160Count
        + Stage168Count
        + Stage176Count
        + Stage192Count
        + Stage224Count);

    public int OpaqueCount => checked(
        OpaqueStage160Count
        + OpaqueStage168Count
        + OpaqueStage176Count
        + OpaqueStage192Count
        + OpaqueStage224Count);

    public int TransparentCount => checked(TotalCount - OpaqueCount);

    public int TotalBytes => checked(
        Stage160Count * 160
        + Stage168Count * 168
        + Stage176Count * 176
        + Stage192Count * 192
        + Stage224Count * 224);

    public int OpaqueBytes => checked(
        OpaqueStage160Count * 160
        + OpaqueStage168Count * 168
        + OpaqueStage176Count * 176
        + OpaqueStage192Count * 192
        + OpaqueStage224Count * 224);

    public int TransparentBytes => checked(TotalBytes - OpaqueBytes);

    // UGG override: UGG7001
    // Why: Stages are identified by their record size in bytes; 160 selects the face count of the 160-byte stage. Stages are identified by their record size in bytes; 168 selects the face count of the 168-byte stage. Stages are identified by their record size in bytes; 176 selects the face count of the 176-byte stage. Stages are identified by their record size in bytes; 192 selects the face count of the 192-byte stage. Stages are identified by their record size in bytes; 224 selects the face count of the 224-byte stage.
    public int Count(int stageBytes) =>
        stageBytes switch
        {
            160 => Stage160Count,
            168 => Stage168Count,
            176 => Stage176Count,
            192 => Stage192Count,
            224 => Stage224Count,
            _ => throw new ArgumentOutOfRangeException(
                nameof(stageBytes),
                stageBytes,
                "The GPU stage size is not registered.")
        };

    // UGG override: UGG7001
    // Why: Stages are identified by their record size in bytes; 160 selects the opaque face count of the 160-byte stage. Stages are identified by their record size in bytes; 168 selects the opaque face count of the 168-byte stage. Stages are identified by their record size in bytes; 176 selects the opaque face count of the 176-byte stage. Stages are identified by their record size in bytes; 192 selects the opaque face count of the 192-byte stage. Stages are identified by their record size in bytes; 224 selects the opaque face count of the 224-byte stage.
    public int OpaqueCountFor(int stageBytes) =>
        stageBytes switch
        {
            160 => OpaqueStage160Count,
            168 => OpaqueStage168Count,
            176 => OpaqueStage176Count,
            192 => OpaqueStage192Count,
            224 => OpaqueStage224Count,
            _ => throw new ArgumentOutOfRangeException(
                nameof(stageBytes),
                stageBytes,
                "The GPU stage size is not registered.")
        };

    public int TransparentCountFor(int stageBytes) =>
        checked(Count(stageBytes) - OpaqueCountFor(stageBytes));

    public GpuStageShape Add(
        int stageBytes,
        int faceCount,
        int payloadBytesPerFace,
        bool opaque)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(faceCount);
        ArgumentOutOfRangeException.ThrowIfNegative(
            payloadBytesPerFace);
        // UGG override: UGG7001
        // Why: The stage size in bytes picks the counters to raise; 160 adds the faces to the 160-byte stage. The stage size in bytes picks the counters to raise; 168 adds the faces to the 168-byte stage. The stage size in bytes picks the counters to raise; 176 adds the faces to the 176-byte stage. The stage size in bytes picks the counters to raise; 192 adds the faces to the 192-byte stage. The stage size in bytes picks the counters to raise; 224 adds the faces to the 224-byte stage.
        GpuStageShape result = stageBytes switch
        {
            160 => this with
            {
                Stage160Count = checked(Stage160Count + faceCount),
                OpaqueStage160Count = checked(
                    OpaqueStage160Count + (opaque ? faceCount : 0))
            },
            168 => this with
            {
                Stage168Count = checked(Stage168Count + faceCount),
                OpaqueStage168Count = checked(
                    OpaqueStage168Count + (opaque ? faceCount : 0))
            },
            176 => this with
            {
                Stage176Count = checked(Stage176Count + faceCount),
                OpaqueStage176Count = checked(
                    OpaqueStage176Count + (opaque ? faceCount : 0))
            },
            192 => this with
            {
                Stage192Count = checked(Stage192Count + faceCount),
                OpaqueStage192Count = checked(
                    OpaqueStage192Count + (opaque ? faceCount : 0))
            },
            224 => this with
            {
                Stage224Count = checked(Stage224Count + faceCount),
                OpaqueStage224Count = checked(
                    OpaqueStage224Count + (opaque ? faceCount : 0))
            },
            _ => throw new ArgumentOutOfRangeException(
                nameof(stageBytes),
                stageBytes,
                "The GPU stage size is not registered.")
        };
        int payloadBytes = checked(
            faceCount * payloadBytesPerFace);
        return result with
        {
            TotalPayloadBytes = checked(
                TotalPayloadBytes + payloadBytes),
            OpaquePayloadBytes = checked(
                OpaquePayloadBytes
                + (opaque ? payloadBytes : 0))
        };
    }
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public readonly record struct PressureChunkShape(
    int OpaqueRecordCount,
    int TransparentRecordCount,
    int OpaqueFaceCount,
    int TransparentFaceCount,
    GpuStageShape GpuStages,
    int TransparentMaskCount,
    int TransparentMaskWords,
    int EmptySections,
    int UniformSections,
    int ExpandedSections,
    int PackedSections,
    int MultiPackedSections,
    int DominantTransparentSections,
    int ResidualTransparentSections,
    int SectionDescriptorCount,
    int SectionValueCount,
    int SectionWordCount,
    int SectionStateWordCount)
{
    public int RecordCount => OpaqueRecordCount + TransparentRecordCount;

    public int FaceCount => OpaqueFaceCount + TransparentFaceCount;

    public int VertexCount => checked(FaceCount * VoxelMath.VerticesPerFace);

    public int IndexCount => checked(FaceCount * VoxelMath.IndicesPerFace);

    public int OpaqueUploadBytes => GpuStages.OpaqueBytes;

    public int TransparentUploadBytes => GpuStages.TransparentBytes;

    public int UploadBytes => GpuStages.TotalBytes;
}

public static class PressureWorkContract
{
    // UGG override: UGG7001
    // Why: These sixteen source chunk indices decide which chunk contents the pressure plan repeats, so changing one changes the workload.
    private static readonly int[] CanonicalSourceCycle =
    [
        5096,
        5777,
        1410,
        3451,
        2948,
        5701,
        7862,
        6207,
        16,
        1410,
        2275,
        2948,
        5,
        7894,
        6207,
        6207
    ];

    // UGG override: UGG7001
    // Why: Each entry is a fixed managed resident byte count for one retention depth from 0 to 20, looked up by that depth.
    private static readonly long[] ManagedResidentBytesByDepth =
    [
        0,
        18_449_920,
        25_888_256,
        36_441_088,
        45_304_832,
        59_119_616,
        64_100_352,
        69_081_088,
        75_700_224,
        93_794_304,
        103_100_416,
        108_212_224,
        113_848_320,
        123_154_432,
        128_135_168,
        130_428_928,
        130_740_224,
        151_199_744,
        159_588_352,
        168_894_464,
        182_132_736
    ];

    public const int DefaultRetentionDepth = 20;
    public const int DefaultResidentDepth = DefaultRetentionDepth;
    // UGG override: UGG7001
    // Why: The source chunk cycle has sixteen entries, and a pressure plan always ends on a whole cycle.
    public const int CanonicalPressureCycleLength = 16;
    public const int CanonicalManagedAdmissionDepth = 14;
    public const int DefaultProgressEveryChunks = 4;
    public const int CanonicalPressureSeed = 17;
    public const int CanonicalPressureCorpusLength = 1_024;
    public const int MaximumFaceRecordsPerChunk = 22_173;
    public const int MaximumVisibleFacesPerChunk = 35_086;
    public const int MaximumTransparentMaskWordsPerChunk = 1_536;
    public const int MaximumUploadBytesPerChunk = 6_468_880;
    public const int MaximumSectionDescriptorsPerChunk =
        VoxelMath.SectionsPerChunk;
    public const int MaximumSectionWordsPerSection = 384 + 36;
    public const int MaximumSectionStateWordsPerSection = 240;
    public const int MaximumSectionValuesPerChunk =
        VoxelMath.SectionsPerChunk * VoxelMath.CellsPerSection;
    public const int MaximumSectionWordsPerChunk =
        VoxelMath.SectionsPerChunk * MaximumSectionWordsPerSection;
    public const int MaximumSectionStateWordsPerChunk =
        VoxelMath.SectionsPerChunk * MaximumSectionStateWordsPerSection;
    public const int MaximumRetainedBytesPerChunk = 7_329_016;
    public static readonly int MaximumPressureStageBytesPerFace =
        CalculateMaximumPressureStageBytesPerFace();
    private static readonly int MaximumPayloadBytes =
        CalculateMaximumPayloadBytes();
    private static readonly byte[] PayloadPatterns =
        CreatePayloadPatterns();
    private static readonly ConcurrentDictionary<(int, int), PressureChunkShape> PlannedShapes = new();
    // UGG override: UGG7001
    // Why: The number of set bits of each four bit stage mask.
    private static readonly int[] EnabledByteCounts =
    [
        0, 1, 1, 2,
        1, 2, 2, 3,
        1, 2, 2, 3,
        2, 3, 3, 4
    ];

    public static int PayloadPatternTableBytes =>
        PayloadPatterns.Length;

    public static ReadOnlySpan<byte> PayloadPatternTable =>
        PayloadPatterns;

    public static int PayloadPatternOffset(
        int seed,
        int stageMask) =>
        checked(
            ((((stageMask & 0b1111) << 8)
                + (seed & byte.MaxValue))
            * MaximumPayloadBytes));

    public const int CanonicalResidentCellCapacity = 655_360;
    public const int CanonicalResidentFaceRecordCapacity = 268_532;
    public const int CanonicalResidentTransparentMaskWordCapacity = 18_496;
    public const int CanonicalResidentPayloadSliceCapacity = 481_532;
    public const int CanonicalResidentUploadByteCapacity = 86_915_248;
    public const int CanonicalResidentSectionDescriptorCapacity = 160;
    public const int CanonicalResidentSectionValueCapacity = 110_980;
    public const int CanonicalResidentSectionWordCapacity = 38_674;
    public const int CanonicalResidentSectionStateWordCapacity = 30_160;
    public const int CanonicalMaximumVertexCapacity = 140_344;
    public const int CanonicalMaximumIndexCapacity = 210_516;
    public const int CanonicalMaximumArraysPerPoolBucket = 15;
    public const int CanonicalRetainedArraysPerPoolBucket = 1;
    public const long CanonicalArenaReservationBytes = 37_157_808;
    public const long CanonicalManagedPoolResidentBytes = 182_132_736;
    public const int GpuCommandPaddingBytesPerFace = 32;
    // UGG override: UGG7001
    // Why: A section has 4096 cells, one bit each, which fill 64 words of 64 bits.
    public const int OccupancyWordsPerSection = 64;
    // UGG override: UGG7001
    // Why: A face has 256 cells, one bit each, which fill 4 words of 64 bits.
    public const int BoundaryWordsPerFace = 4;
    // UGG override: UGG7001
    // Why: A section, like a cube, has six faces, and each has its own boundary bits.
    public const int BoundaryFaceCount = 6;
    public const int BoundaryWordsPerSection =
        BoundaryWordsPerFace * BoundaryFaceCount;

    public static readonly int MaximumVerticesPerChunk =
        checked(MaximumVisibleFacesPerChunk * VoxelMath.VerticesPerFace);

    public static readonly int MaximumIndicesPerChunk =
        checked(MaximumVisibleFacesPerChunk * VoxelMath.IndicesPerFace);

    public static long SourceInputBytesPerChunk =>
        checked((long)VoxelMath.CellsPerChunk * (sizeof(ushort) + sizeof(short)));

    public static PressureChunkPlanEntry[] CreateCanonicalChunkPlan(
        int seed,
        long requestedCumulativeDemandBytes,
        int minimumChunks)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            requestedCumulativeDemandBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(
            minimumChunks);
        VoxelCell[] cells =
            GC.AllocateUninitializedArray<VoxelCell>(
                VoxelMath.CellsPerChunk);
        SectionSummary[] sections =
            GC.AllocateUninitializedArray<SectionSummary>(
                VoxelMath.SectionsPerChunk);
        List<PressureChunkPlanEntry> entries = [];
        long realizedDemand = 0;
        while (realizedDemand
                    < requestedCumulativeDemandBytes
            || entries.Count < minimumChunks
            || entries.Count % CanonicalPressureCycleLength != 0)
        {
            int chunkId = entries.Count;
            PressureChunkShape shape = PlanChunkShape(
                seed,
                chunkId,
                cells,
                sections);
            long demand = CalculateLogicalDemand(shape);
            entries.Add(new PressureChunkPlanEntry(
                chunkId,
                demand,
                checked(
                    (long)VoxelMath.CellsPerChunk
                    + shape.FaceCount),
                shape));
            realizedDemand = checked(
                realizedDemand + demand);
        }

        return entries.ToArray();
    }

    // A chunk's content depends on the seed and its source index alone, so
    // capacity planning generates each shape once per process.
    public static PressureChunkShape PlanChunkShape(
        int seed,
        int chunkId,
        Span<VoxelCell> cells,
        Span<SectionSummary> sections)
    {
        (int, int) key = (seed, PressureSourceChunkIndex(chunkId));
        if (!PlannedShapes.TryGetValue(key, out PressureChunkShape shape))
        {
            shape = GenerateChunk(seed, chunkId, cells, sections);
            PlannedShapes[key] = shape;
        }

        return shape;
    }

    public static int PressureSourceChunkIndex(int chunkId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(chunkId);
        return CanonicalSourceCycle[
            chunkId % CanonicalPressureCycleLength];
    }

    public static long CanonicalManagedResidentBytes(int retentionDepth)
    {
        if ((uint)retentionDepth
            >= (uint)ManagedResidentBytesByDepth.Length
            || retentionDepth == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(retentionDepth));
        }

        return ManagedResidentBytesByDepth[retentionDepth];
    }

    // UGG override: UGG7001
    // Why: An empty upload still counts as one byte in this demand figure, which the managed and native sides share. An empty record range still counts as one record in this demand figure, which the managed and native sides share. An empty transparent-mask range still counts as one word in this demand figure, which the managed and native sides share. An empty section-value range still counts as one value in this demand figure, which the managed and native sides share. An empty section-word range still counts as one word in this demand figure, which the managed and native sides share. An empty section-state range still counts as one word in this demand figure, which the managed and native sides share. An empty vertex range still counts as one vertex in this demand figure, which the managed and native sides share. An empty index range still counts as one index in this demand figure, which the managed and native sides share. A chunk without faces still counts one payload slice in this demand figure, which the managed and native sides share.
    public static long CalculateLogicalDemand(PressureChunkShape shape) =>
        checked(
            (long)VoxelMath.CellsPerChunk * VoxelMath.VoxelCellBytes
            + (long)Math.Max(1, shape.RecordCount) * VoxelMath.FaceRecordBytes
            + (long)Math.Max(1, shape.TransparentMaskWords) * sizeof(ulong)
            + (long)shape.SectionDescriptorCount
                * VoxelMath.SectionPrerenderDescriptorBytes
            + (long)Math.Max(1, shape.SectionValueCount) * sizeof(ushort)
            + (long)Math.Max(1, shape.SectionWordCount) * sizeof(uint)
            + (long)Math.Max(1, shape.SectionStateWordCount) * sizeof(ulong)
            + (long)Math.Max(1, shape.VertexCount) * VoxelMath.VertexBytes
            + (long)Math.Max(1, shape.IndexCount) * VoxelMath.IndexBytes
            + (long)Math.Max(1, shape.FaceCount) * VoxelMath.PayloadSliceBytes
            + Math.Max(1, shape.UploadBytes));

    // UGG override: UGG7001
    // Why: An empty upload still counts as one byte in the retained bytes that the capacity check limits. An empty section-value range still counts as one value in the retained bytes that the capacity check limits. An empty section-word range still counts as one word in the retained bytes that the capacity check limits. An empty section-state range still counts as one word in the retained bytes that the capacity check limits. A chunk without faces still counts one payload slice in the retained bytes that the capacity check limits.
    public static long CalculateRetainedLogicalBytes(PressureChunkShape shape) =>
        checked(
            (long)shape.SectionDescriptorCount
                * VoxelMath.SectionPrerenderDescriptorBytes
            + (long)Math.Max(1, shape.SectionValueCount) * sizeof(ushort)
            + (long)Math.Max(1, shape.SectionWordCount) * sizeof(uint)
            + (long)Math.Max(1, shape.SectionStateWordCount) * sizeof(ulong)
            + (long)Math.Max(1, shape.FaceCount) * VoxelMath.PayloadSliceBytes
            + Math.Max(1, shape.UploadBytes));

    public static void EnsurePressureCapacity(PressureChunkShape shape)
    {
        long retainedBytes = CalculateRetainedLogicalBytes(shape);
        if (shape.RecordCount > MaximumFaceRecordsPerChunk
            || shape.FaceCount > MaximumVisibleFacesPerChunk
            || shape.TransparentMaskWords > MaximumTransparentMaskWordsPerChunk
            || shape.UploadBytes > MaximumUploadBytesPerChunk
            || shape.SectionDescriptorCount > MaximumSectionDescriptorsPerChunk
            || shape.SectionValueCount > MaximumSectionValuesPerChunk
            || shape.SectionWordCount > MaximumSectionWordsPerChunk
            || shape.SectionStateWordCount > MaximumSectionStateWordsPerChunk
            || retainedBytes > MaximumRetainedBytesPerChunk)
        {
            throw new InvalidDataException(
                $"Canonical pressure shape exceeded its predeclared bounded capacity: "
                + $"{shape.RecordCount} records/{shape.FaceCount} faces/"
                + $"{shape.TransparentMaskWords} transparent-mask words/"
                + $"{shape.SectionDescriptorCount} section descriptors/"
                + $"{shape.SectionValueCount} section values/"
                + $"{shape.SectionWordCount} section words/"
                + $"{shape.SectionStateWordCount} section-state words/"
                + $"{shape.UploadBytes} upload bytes/"
                + $"{retainedBytes} retained bytes versus "
                + $"{MaximumFaceRecordsPerChunk}/"
                + $"{MaximumVisibleFacesPerChunk}/"
                + $"{MaximumTransparentMaskWordsPerChunk}/"
                + $"{MaximumSectionDescriptorsPerChunk}/"
                + $"{MaximumSectionValuesPerChunk}/"
                + $"{MaximumSectionWordsPerChunk}/"
                + $"{MaximumSectionStateWordsPerChunk}/"
                + $"{MaximumUploadBytesPerChunk}/"
                + $"{MaximumRetainedBytesPerChunk}.");
        }
    }

    public static void GenerateCells(int seed, int chunkId, Span<VoxelCell> cells)
    {
        if (cells.Length != VoxelMath.CellsPerChunk)
        {
            throw new ArgumentException("The pressure build requires one complete canonical chunk.", nameof(cells));
        }

        VoxelMath.FillPressureCells(
            seed,
            PressureSourceChunkIndex(chunkId),
            cells);
    }

    public static PressureChunkShape DeriveChunkShape(
        Span<VoxelCell> cells,
        Span<SectionSummary> sectionSummaries)
    {
        if (cells.Length != VoxelMath.CellsPerChunk)
        {
            throw new ArgumentException(
                "The cell buffer does not cover one canonical chunk.", nameof(cells));
        }

        if (sectionSummaries.Length != VoxelMath.SectionsPerChunk)
        {
            throw new ArgumentException(
                "The section summary buffer does not cover one canonical chunk.",
                nameof(sectionSummaries));
        }

        FaceScratch scratch = t_faceScratch ??= new FaceScratch();
        CopiedFacePlanes planes = new(cells, scratch);
        return DeriveChunkShape(cells, sectionSummaries, scratch, ref planes);
    }

    // GenerateCells followed by DeriveChunkShape, with the same results, in one
    // pass: each plane is generated into the face scratch one plane ahead of
    // its masks, and each cell is written once, complete.
    public static PressureChunkShape GenerateChunk(
        int seed,
        int chunkId,
        Span<VoxelCell> cells,
        Span<SectionSummary> sectionSummaries)
    {
        if (cells.Length != VoxelMath.CellsPerChunk)
        {
            throw new ArgumentException("The pressure build requires one complete canonical chunk.", nameof(cells));
        }

        if (sectionSummaries.Length != VoxelMath.SectionsPerChunk)
        {
            throw new ArgumentException(
                "The section summary buffer does not cover one canonical chunk.",
                nameof(sectionSummaries));
        }

        FaceScratch scratch = t_faceScratch ??= new FaceScratch();
        GeneratedFacePlanes planes = new(
            seed,
            PressureSourceChunkIndex(chunkId),
            scratch);
        return DeriveChunkShape(cells, sectionSummaries, scratch, ref planes);
    }

    // The padded scratch's air border makes every neighbor read a plain load.
    // Plane z + 1 is loaded before plane z's masks, which need it.
    private static PressureChunkShape DeriveChunkShape<TPlanes>(
        Span<VoxelCell> cells,
        Span<SectionSummary> sectionSummaries,
        FaceScratch scratch,
        ref TPlanes planes)
        where TPlanes : IFacePlanes, allows ref struct
    {
        Span<ushort> ids = scratch.Ids;
        Span<ushort> kinds = scratch.Kinds;
        planes.Load(0);
        ReadOnlySpan<BlockTypeDescriptor> types = VoxelMath.BlockTypes;
        ReadOnlySpan<bool> transparentByType = TransparentByType;
        ReadOnlySpan<byte> typeIndexById = VoxelMath.TypeIndexById;
        Span<int> recordsByType = stackalloc int[types.Length];
        Span<int> facesByType = stackalloc int[types.Length];

        // Per-section type counts for the section summaries, gathered in the
        // same pass; air is added from the occupied count afterwards.
        int typeCount = types.Length;
        Span<int> sectionCounts =
            stackalloc int[VoxelMath.SectionsPerChunk * typeCount];
        Span<int> sectionTransparentCounts =
            stackalloc int[VoxelMath.SectionsPerChunk * typeCount];
        // UGG override: UGG7001
        // Why: One occupied-cell counter for each section of the chunk; the number is a small constant, so the stack holds it.
        Span<int> sectionOccupied = stackalloc int[VoxelMath.SectionsPerChunk];
        Span<ushort> rowMasks = stackalloc ushort[VoxelMath.ChunkDimension];
        int cell = 0;
        for (int z = 0; z < VoxelMath.ChunkDimension; z++)
        {
            if (z + 1 < VoxelMath.ChunkDimension)
            {
                planes.Load(z + 1);
            }

            for (int y = 0; y < VoxelMath.ChunkDimension; y++)
            {
                int padded = FaceScratch.Interior(y, z);

                int sectionRow =
                    ((z / VoxelMath.SectionDimension) * VoxelMath.SectionsPerAxis
                        + y / VoxelMath.SectionDimension)
                    * VoxelMath.SectionsPerAxis;

                // A half row (16 cells, one section) at a time, eight cells per
                // vector: a transparent block shows a face toward any other ID,
                // air included; an opaque block toward air or transparent blocks;
                // air shows none.
                // UGG override: UGG7001
                // Why: The vector compares take eight cells at a time.
                const int Lanes = 8;
                // UGG override: UGG7001
                // Why: Each step handles sixteen cells, two vectors of eight, which is the part of one row inside one section.
                for (int x = 0; x < VoxelMath.ChunkDimension; x += 2 * Lanes)
                {
                    int at = padded + x;
                    Vector128<ushort> lowId = Vector128.Create<ushort>(ids.Slice(at));
                    Vector128<ushort> highId = Vector128.Create<ushort>(ids.Slice(at + Lanes));
                    Vector128<ushort> lowMask = FaceMasks(ids, kinds, at, lowId);
                    Vector128<ushort> highMask = FaceMasks(ids, kinds, at + Lanes, highId);
                    lowMask.CopyTo(rowMasks.Slice(x));
                    highMask.CopyTo(rowMasks.Slice(x + Lanes));

                    // Count the half row's cells per type with one compare per type,
                    // not one counter update per cell.
                    int section = sectionRow + x / VoxelMath.SectionDimension;
                    // UGG override: UGG7001
                    // Why: The vectors cover sixteen cells, so after the complement only the low sixteen bits are kept, one for each cell.
                    uint visibleBits = ~HalfRowBits(
                        Vector128.Equals(lowMask, Vector128<ushort>.Zero),
                        Vector128.Equals(highMask, Vector128<ushort>.Zero)) & 0xFFFF;
                    Vector128<ushort> lowFaces = FaceCounts(lowMask);
                    Vector128<ushort> highFaces = FaceCounts(highMask);
                    uint matchedBits = HalfRowBits(
                        Vector128.Equals(lowId, Vector128<ushort>.Zero),
                        Vector128.Equals(highId, Vector128<ushort>.Zero));
                    sectionOccupied[section] += 2 * Lanes - BitOperations.PopCount(matchedBits);

                    // Many half rows hold one registered ID (air, uniform sections,
                    // solid terrain): count them without the per-type compares.
                    ushort firstId = ids[at];
                    Vector128<ushort> first = Vector128.Create(firstId);
                    int firstType = typeIndexById[firstId];
                    if (firstType != 0
                        && types[firstType].Id == firstId
                        && Vector128.EqualsAll(lowId, first)
                        && Vector128.EqualsAll(highId, first))
                    {
                        sectionCounts[section * typeCount + firstType] += 2 * Lanes;
                        sectionTransparentCounts[section * typeCount + firstType] +=
                            transparentByType[firstType] ? 2 * Lanes : 0;
                        recordsByType[firstType] += BitOperations.PopCount(visibleBits);
                        facesByType[firstType] += Vector128.Sum(lowFaces + highFaces);
                        continue;
                    }

                    if (firstId == VoxelMath.AirBlockId
                        && Vector128.EqualsAll(lowId, first)
                        && Vector128.EqualsAll(highId, first))
                    {
                        continue;
                    }

                    for (int typeIndex = 1; typeIndex < typeCount; typeIndex++)
                    {
                        Vector128<ushort> typeId = Vector128.Create((ushort)types[typeIndex].Id);
                        Vector128<ushort> lowMatch = Vector128.Equals(lowId, typeId);
                        Vector128<ushort> highMatch = Vector128.Equals(highId, typeId);
                        uint matchBits = HalfRowBits(lowMatch, highMatch);
                        if (matchBits == 0)
                        {
                            continue;
                        }

                        matchedBits |= matchBits;
                        int matches = BitOperations.PopCount(matchBits);
                        sectionCounts[section * typeCount + typeIndex] += matches;
                        sectionTransparentCounts[section * typeCount + typeIndex] +=
                            transparentByType[typeIndex] ? matches : 0;
                        recordsByType[typeIndex] +=
                            BitOperations.PopCount(matchBits & visibleBits);
                        facesByType[typeIndex] += Vector128.Sum(
                            (lowFaces & lowMatch) + (highFaces & highMatch));
                    }

                    // Unregistered IDs count as type 0, as TypeIndexById maps
                    // them; a visible one fails as the registry lookup does.
                    // UGG override: UGG7001
                    // Why: The vectors cover sixteen cells, so after the complement only the low sixteen bits are kept, one for each cell.
                    uint unregisteredBits = ~matchedBits & 0xFFFF;
                    if (unregisteredBits != 0)
                    {
                        sectionCounts[section * typeCount] +=
                            BitOperations.PopCount(unregisteredBits);
                        if ((unregisteredBits & visibleBits) != 0)
                        {
                            _ = VoxelMath.RegisteredType(ids[
                                at + BitOperations.TrailingZeroCount(
                                    unregisteredBits & visibleBits)]);
                        }
                    }
                }

                planes.StoreRow(
                    cells.Slice(cell, VoxelMath.ChunkDimension),
                    y,
                    z,
                    rowMasks);
                cell += VoxelMath.ChunkDimension;
            }
        }

        // Stage totals are linear in faces, so each type is added once.
        ReadOnlySpan<bool> transparentById = VoxelMath.TransparentById;
        int opaqueRecords = 0;
        int transparentRecords = 0;
        int opaqueFaces = 0;
        int transparentFaces = 0;
        GpuStageShape gpuStages = default;
        for (int typeIndex = 0; typeIndex < types.Length; typeIndex++)
        {
            int faceCount = facesByType[typeIndex];
            // UGG override: UGG3105
            // Why: A block type with no visible face adds nothing to the record, face or stage totals.
            if (faceCount == 0)
            {
                continue;
            }

            ref readonly BlockTypeDescriptor type = ref types[typeIndex];
            bool transparent = transparentById[type.Id];
            if (transparent)
            {
                transparentRecords += recordsByType[typeIndex];
                transparentFaces += faceCount;
            }
            else
            {
                opaqueRecords += recordsByType[typeIndex];
                opaqueFaces += faceCount;
            }

            gpuStages = gpuStages.Add(
                PressureStageBytes(type),
                faceCount,
                type.PayloadBytes,
                opaque: !transparent);
        }

        int empty = 0;
        int uniform = 0;
        int expanded = 0;
        int packed = 0;
        int multiPacked = 0;
        int transparentMasks = 0;
        int dominant = 0;
        int residual = 0;
        int sectionValues = 0;
        int sectionWords = 0;
        int sectionStateWords = 0;
        for (int section = 0; section < sectionSummaries.Length; section++)
        {
            Span<int> counts = sectionCounts.Slice(section * typeCount, typeCount);
            counts[0] += VoxelMath.CellsPerSection - sectionOccupied[section];
            SectionSummary summary = VoxelMath.SummarizeSection(
                counts,
                sectionTransparentCounts.Slice(section * typeCount, typeCount),
                cells[SectionBaseCell(section)].BlockId);
            sectionSummaries[section] = summary;
            // UGG override: UGG3105
            // Why: All five representation kinds have a case here, so every section is counted under its kind.
            switch (summary.Kind)
            {
                case SectionRepresentationKind.Empty: empty++; break;
                case SectionRepresentationKind.Uniform: uniform++; break;
                case SectionRepresentationKind.Expanded: expanded++; break;
                case SectionRepresentationKind.Packed: packed++; break;
                case SectionRepresentationKind.MultiPacked: multiPacked++; break;
            }

            transparentMasks += summary.TransparentIds;
            if (summary.HasDominantTransparentId)
            {
                dominant++;
            }

            if (summary.HasResidualTransparentIds)
            {
                residual++;
            }

            sectionValues = checked(
                sectionValues + SectionValueCount(summary));
            sectionWords = checked(
                sectionWords + SectionWordCount(summary));
            sectionStateWords = checked(
                sectionStateWords + SectionStateWordCount(summary));
        }

        int maskWords = checked(transparentMasks * VoxelMath.TransparentMaskWordsPerId);
        PressureChunkShape shape = new(
            opaqueRecords,
            transparentRecords,
            opaqueFaces,
            transparentFaces,
            gpuStages,
            transparentMasks,
            maskWords,
            empty,
            uniform,
            expanded,
            packed,
            multiPacked,
            dominant,
            residual,
            VoxelMath.SectionsPerChunk,
            sectionValues,
            sectionWords,
            sectionStateWords);
        EnsurePressureCapacity(shape);
        return shape;
    }

    // Indexed like VoxelMath.BlockTypes.
    private static readonly int[] PressureStageBytesByType =
        Array.ConvertAll(VoxelMath.BlockTypes, PressureStageBytes);

    private const ushort AirKind = 0;
    private const ushort OpaqueKind = 1;
    private const ushort TransparentKind = 2;

    // The IDs VoxelMath.TransparentById marks, all registered.
    private static readonly ushort[] TransparentIds = Array.ConvertAll(
        Array.FindAll(VoxelMath.BlockTypes, static type => VoxelMath.TransparentById[type.Id]),
        static type => checked((ushort)type.Id));

    // Visibility kind per block ID; unregistered IDs count as opaque, as
    // VoxelMath.TransparentById reports them.
    private static readonly byte[] KindById = CreateKindById();

    private static byte[] CreateKindById()
    {
        byte[] lookup = new byte[ushort.MaxValue + 1];
        for (int blockId = 0; blockId < lookup.Length; blockId++)
        {
            lookup[blockId] = blockId == VoxelMath.AirBlockId
                ? (byte)AirKind
                : VoxelMath.TransparentById[blockId]
                    ? (byte)TransparentKind
                    : (byte)OpaqueKind;
        }

        return lookup;
    }

    // Indexed like VoxelMath.BlockTypes.
    private static readonly bool[] TransparentByType =
        Array.ConvertAll(VoxelMath.BlockTypes, static type => VoxelMath.TransparentById[type.Id]);

    // Face masks of eight cells starting at padded index at.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> FaceMasks(
        ReadOnlySpan<ushort> ids,
        ReadOnlySpan<ushort> kinds,
        int at,
        Vector128<ushort> id)
    {
        Vector128<ushort> kind = Vector128.Create<ushort>(kinds.Slice(at));
        Vector128<ushort> transparent = Vector128.Equals(kind, Vector128.Create(TransparentKind));
        return Vector128.AndNot(
            (FaceVisible(ids, kinds, at - 1, id, transparent) & Vector128.Create((ushort)(1 << 0)))
            | (FaceVisible(ids, kinds, at + 1, id, transparent) & Vector128.Create((ushort)(1 << 1)))
            | (FaceVisible(ids, kinds, at - FaceScratch.RowStride, id, transparent) & Vector128.Create((ushort)(1 << 2)))
            | (FaceVisible(ids, kinds, at + FaceScratch.RowStride, id, transparent) & Vector128.Create((ushort)(1 << 3)))
            | (FaceVisible(ids, kinds, at - FaceScratch.PlaneStride, id, transparent) & Vector128.Create((ushort)(1 << 4)))
            | (FaceVisible(ids, kinds, at + FaceScratch.PlaneStride, id, transparent) & Vector128.Create((ushort)(1 << 5))),
            Vector128.Equals(kind, Vector128.Create(AirKind)));
    }

    // Lane bits of two 8-lane comparisons as one 16-bit mask.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HalfRowBits(Vector128<ushort> low, Vector128<ushort> high) =>
        Vector128.ExtractMostSignificantBits(low)
        | (Vector128.ExtractMostSignificantBits(high) << Vector128<ushort>.Count);

    // Set bits per lane of 6-bit face masks.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> FaceCounts(Vector128<ushort> masks)
    {
        Vector128<ushort> one = Vector128<ushort>.One;
        return (masks & one)
            + ((masks >> 1) & one)
            + ((masks >> 2) & one)
            + ((masks >> 3) & one)
            + ((masks >> 4) & one)
            + (masks >> 5);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> FaceVisible(
        ReadOnlySpan<ushort> ids,
        ReadOnlySpan<ushort> kinds,
        int neighbor,
        Vector128<ushort> id,
        Vector128<ushort> transparent)
    {
        Vector128<ushort> otherId = ~Vector128.Equals(
            Vector128.Create<ushort>(ids.Slice(neighbor)),
            id);
        Vector128<ushort> seeThrough = ~Vector128.Equals(
            Vector128.Create<ushort>(kinds.Slice(neighbor)),
            Vector128.Create(OpaqueKind));
        return Vector128.ConditionalSelect(transparent, otherId, seeThrough);
    }

    // One chunk's block IDs and visibility kinds with a one-cell air border.
    // The border is never written, so it stays air across chunks.
    private sealed class FaceScratch
    {
        // UGG override: UGG7001
        // Why: One air cell on every side of the canonical chunk.
        internal const int Side = VoxelMath.ChunkDimension + 2;
        internal const int RowStride = Side;
        internal const int PlaneStride = Side * Side;

        internal readonly ushort[] Ids = new ushort[Side * Side * Side];
        internal readonly ushort[] Kinds = new ushort[Side * Side * Side];

        // One section's IDs in its local order, for its values and indices.
        internal readonly ushort[] SectionIds = new ushort[VoxelMath.CellsPerSection];

        // One section's IDs row by row (X fastest), gathered once per section.
        internal readonly ushort[] SectionRows = new ushort[VoxelMath.CellsPerSection];

        // Densities of two planes for GeneratedFacePlanes: z and z + 1.
        // UGG override: UGG7001
        // Why: Densities are held for two planes of the chunk at a time, z and z plus one.
        internal readonly short[] Densities =
            new short[2 * VoxelMath.ChunkDimension * VoxelMath.ChunkDimension];

        internal static int DensityIndex(int x, int y, int z) =>
            ((z & 1) * VoxelMath.ChunkDimension + y) * VoxelMath.ChunkDimension + x;

        // Padded index of cell (0, y, z).
        internal static int Interior(int y, int z) =>
            (z + 1) * PlaneStride + (y + 1) * RowStride + 1;
    }

    [ThreadStatic]
    private static FaceScratch? t_faceScratch;

    // Where DeriveChunkShape's planes come from and how its rows are stored.
    private interface IFacePlanes
    {
        // Puts plane z's IDs and kinds into the face scratch.
        void Load(int z);

        // Stores one row's face masks; StoreRow runs after Load(z + 1).
        void StoreRow(Span<VoxelCell> row, int y, int z, scoped ReadOnlySpan<ushort> masks);
    }

    // Planes of existing cells: the cells keep their IDs, densities and
    // sections and receive only their masks.
    private readonly ref struct CopiedFacePlanes : IFacePlanes
    {
        private readonly ReadOnlySpan<VoxelCell> _cells;
        private readonly FaceScratch _scratch;

        internal CopiedFacePlanes(ReadOnlySpan<VoxelCell> cells, FaceScratch scratch)
        {
            _cells = cells;
            _scratch = scratch;
        }

        public void Load(int z)
        {
            ReadOnlySpan<byte> kindById = KindById;
            Span<ushort> ids = _scratch.Ids;
            Span<ushort> kinds = _scratch.Kinds;
            for (int y = 0; y < VoxelMath.ChunkDimension; y++)
            {
                ReadOnlySpan<VoxelCell> row = _cells.Slice(
                    VoxelMath.CellIndex(0, y, z),
                    VoxelMath.ChunkDimension);
                int padded = FaceScratch.Interior(y, z);
                for (int x = 0; x < row.Length; x++)
                {
                    ushort id = row[x].BlockId;
                    ids[padded + x] = id;
                    kinds[padded + x] = kindById[id];
                }
            }
        }

        public void StoreRow(Span<VoxelCell> row, int y, int z, scoped ReadOnlySpan<ushort> masks)
        {
            ReadOnlySpan<ushort> kinds = _scratch.Kinds.AsSpan(
                FaceScratch.Interior(y, z),
                VoxelMath.ChunkDimension);
            for (int x = 0; x < row.Length; x++)
            {
                int mask = masks[x];
                bool transparent = kinds[x] == TransparentKind;
                ref VoxelCell target = ref row[x];
                target.FaceMask = mask;
                target.OpaqueMask = !transparent ? mask : 0;
                target.TransparentMask = transparent ? mask : 0;
            }
        }
    }

    // Planes generated as GenerateCells would: IDs and kinds go to the face
    // scratch, densities to a two-plane buffer, and each row's cells are
    // written whole once their masks are known.
    private ref struct GeneratedFacePlanes : IFacePlanes, VoxelMath.IPressureCellSink
    {
        private readonly int _seed;
        private readonly int _chunkIndex;
        private readonly FaceScratch _scratch;

        internal GeneratedFacePlanes(int seed, int chunkIndex, FaceScratch scratch)
        {
            _seed = seed;
            _chunkIndex = chunkIndex;
            _scratch = scratch;
        }

        public void Load(int z) =>
            VoxelMath.FillPressurePlanes(_seed, _chunkIndex, z, z + 1, ref this);

        public readonly void WriteRow(int y, int z, scoped ReadOnlySpan<ushort> blockIds, scoped ReadOnlySpan<short> densities)
        {
            int padded = FaceScratch.Interior(y, z);
            blockIds.CopyTo(_scratch.Ids.AsSpan(padded, VoxelMath.ChunkDimension));
            densities.CopyTo(_scratch.Densities.AsSpan(
                FaceScratch.DensityIndex(0, y, z),
                VoxelMath.ChunkDimension));

            // Kinds as KindById gives them: air 0, opaque 1, transparent 2.
            Span<ushort> kinds = _scratch.Kinds.AsSpan(padded, VoxelMath.ChunkDimension);
            ReadOnlySpan<ushort> transparentIds = TransparentIds;
            Vector128<ushort> one = Vector128<ushort>.One;
            for (int x = 0; x < blockIds.Length; x += Vector128<ushort>.Count)
            {
                Vector128<ushort> id = Vector128.Create(blockIds.Slice(x));
                Vector128<ushort> transparent = Vector128<ushort>.Zero;
                foreach (ref readonly ushort transparentId in transparentIds)
                {
                    transparent |= Vector128.Equals(id, Vector128.Create(transparentId));
                }

                (Vector128.AndNot(one, Vector128.Equals(id, Vector128<ushort>.Zero))
                    + (transparent & one)).CopyTo(kinds.Slice(x));
            }
        }

        public readonly void StoreRow(Span<VoxelCell> row, int y, int z, scoped ReadOnlySpan<ushort> masks)
        {
            int padded = FaceScratch.Interior(y, z);
            ReadOnlySpan<ushort> ids = _scratch.Ids.AsSpan(padded, VoxelMath.ChunkDimension);
            ReadOnlySpan<ushort> kinds = _scratch.Kinds.AsSpan(padded, VoxelMath.ChunkDimension);
            ReadOnlySpan<short> densities = _scratch.Densities.AsSpan(
                FaceScratch.DensityIndex(0, y, z),
                VoxelMath.ChunkDimension);
            int sectionRow =
                ((z / VoxelMath.SectionDimension) * VoxelMath.SectionsPerAxis
                    + y / VoxelMath.SectionDimension)
                * VoxelMath.SectionsPerAxis;
            for (int x = 0; x < row.Length; x++)
            {
                int mask = masks[x];
                bool transparent = kinds[x] == TransparentKind;
                row[x] = new VoxelCell
                {
                    BlockId = ids[x],
                    Density = densities[x],
                    FaceMask = mask,
                    OpaqueMask = !transparent ? mask : 0,
                    TransparentMask = transparent ? mask : 0,
                    Section = sectionRow + x / VoxelMath.SectionDimension
                };
            }
        }
    }

    public static string BuildAndVerifySectionRepresentations(
        int chunkId,
        ReadOnlySpan<VoxelCell> cells,
        ReadOnlySpan<SectionSummary> summaries,
        Span<SectionPrerenderDescriptor> descriptors,
        Span<ushort> values,
        Span<uint> words,
        Span<ulong> states)
    {
        BuildSectionRepresentations(
            cells,
            summaries,
            descriptors,
            values,
            words,
            states);
        return VerifyAndHashSectionRepresentations(
            chunkId,
            cells,
            summaries,
            descriptors,
            values,
            words,
            states);
    }

    public static string BuildAndVerifySectionRepresentations(
        int chunkId,
        ReadOnlySpan<VoxelCell> cells,
        ReadOnlySpan<SectionSummary> summaries,
        Span<SectionPrerenderDescriptor> descriptors,
        Span<ushort> values,
        Span<uint> words,
        Span<ulong> states,
        Span<ulong> transparentMasks)
    {
        BuildSectionRepresentations(
            cells,
            summaries,
            descriptors,
            values,
            words,
            states,
            transparentMasks);
        return VerifyAndHashSectionRepresentations(
            chunkId,
            cells,
            summaries,
            descriptors,
            values,
            words,
            states);
    }

    public static void BuildSectionRepresentations(
        ReadOnlySpan<VoxelCell> cells,
        ReadOnlySpan<SectionSummary> summaries,
        Span<SectionPrerenderDescriptor> descriptors,
        Span<ushort> values,
        Span<uint> words,
        Span<ulong> states) =>
        BuildSectionRepresentationsCore(
            cells,
            summaries,
            descriptors,
            values,
            words,
            states,
            [],
            buildTransparentMasks: false);

    public static void BuildSectionRepresentations(
        ReadOnlySpan<VoxelCell> cells,
        ReadOnlySpan<SectionSummary> summaries,
        Span<SectionPrerenderDescriptor> descriptors,
        Span<ushort> values,
        Span<uint> words,
        Span<ulong> states,
        Span<ulong> transparentMasks) =>
        BuildSectionRepresentationsCore(
            cells,
            summaries,
            descriptors,
            values,
            words,
            states,
            transparentMasks,
            buildTransparentMasks: true);

    private static void BuildSectionRepresentationsCore(
        ReadOnlySpan<VoxelCell> cells,
        ReadOnlySpan<SectionSummary> summaries,
        Span<SectionPrerenderDescriptor> descriptors,
        Span<ushort> values,
        Span<uint> words,
        Span<ulong> states,
        Span<ulong> transparentMasks,
        bool buildTransparentMasks)
    {
        ValidateSectionRepresentationRanges(
            cells,
            summaries,
            descriptors,
            values,
            words,
            states);
        int valueCursor = 0;
        int wordCursor = 0;
        int stateCursor = 0;
        int maskCursor = 0;
        int expectedMaskWords = 0;
        if (buildTransparentMasks)
        {
            foreach (ref readonly var sectionIndexValue in summaries)
            {
                expectedMaskWords = checked(
                    expectedMaskWords
                    + sectionIndexValue.TransparentIds
                        * VoxelMath.TransparentMaskWordsPerId);
            }

            if (transparentMasks.Length != expectedMaskWords)
            {
                throw new ArgumentException(
                    "The transparent-mask range does not match the classified sections.",
                    nameof(transparentMasks));
            }

            transparentMasks.Clear();
        }

        states.Clear();
        for (int sectionIndex = 0;
            // UGG override: UGG7001
            // Why: Every section of the chunk is built, in index order, because each one's ranges start where the previous ones end.
            sectionIndex < VoxelMath.SectionsPerChunk;
            sectionIndex++)
        {
            SectionSummary summary = summaries[sectionIndex];
            int valueLength = SectionValueCount(summary);
            int wordLength = SectionWordCount(summary);
            int stateLength = SectionStateWordCount(summary);
            int maskLength = buildTransparentMasks
                ? checked(
                    summary.TransparentIds
                        * VoxelMath.TransparentMaskWordsPerId)
                : 0;
            int stateStart = stateCursor;
            SpanSectionInitializationBuffer<ushort> valueBuffer = new(
                values.Slice(valueCursor, valueLength));
            SpanSectionInitializationBuffer<uint> wordBuffer = new(
                words.Slice(wordCursor, wordLength));
            SectionPrerenderDescriptor descriptor =
                BuildSectionRepresentation<
                    SpanSectionInitializationBuffer<ushort>,
                    SpanSectionInitializationBuffer<uint>>(
                cells,
                sectionIndex,
                summary,
                ref valueBuffer,
                ref wordBuffer,
                states.Slice(stateStart, stateLength),
                transparentMasks.Slice(maskCursor, maskLength),
                clearStates: false,
                clearTransparentMasks: false,
                ref valueCursor,
                ref wordCursor,
                ref stateCursor);
            descriptors[sectionIndex] = descriptor;
            maskCursor = checked(maskCursor + maskLength);
        }

        if (valueCursor != values.Length
            || wordCursor != words.Length
            || stateCursor != states.Length
            || (buildTransparentMasks
                && maskCursor != transparentMasks.Length))
        {
            throw new InvalidDataException(
                "Section prerender layout did not fill its exact typed ranges.");
        }
    }

    public static SectionPrerenderDescriptor BuildSectionRepresentation(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex,
        SectionSummary summary,
        Span<ushort> values,
        Span<uint> words,
        Span<ulong> states,
        ref int valueCursor,
        ref int wordCursor,
        ref int stateCursor)
    {
        SpanSectionInitializationBuffer<ushort> valueBuffer = new(values);
        SpanSectionInitializationBuffer<uint> wordBuffer = new(words);
        return BuildSectionRepresentation<
            SpanSectionInitializationBuffer<ushort>,
            SpanSectionInitializationBuffer<uint>>(
            cells,
            sectionIndex,
            summary,
            ref valueBuffer,
            ref wordBuffer,
            states,
            [],
            clearStates: true,
            clearTransparentMasks: false,
            ref valueCursor,
            ref wordCursor,
            ref stateCursor);
    }

    public static SectionPrerenderDescriptor BuildSectionRepresentation(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex,
        SectionSummary summary,
        Span<ushort> values,
        Span<uint> words,
        Span<ulong> states,
        Span<ulong> transparentMasks,
        ref int valueCursor,
        ref int wordCursor,
        ref int stateCursor)
    {
        SpanSectionInitializationBuffer<ushort> valueBuffer = new(values);
        SpanSectionInitializationBuffer<uint> wordBuffer = new(words);
        return BuildSectionRepresentation<
            SpanSectionInitializationBuffer<ushort>,
            SpanSectionInitializationBuffer<uint>>(
            cells,
            sectionIndex,
            summary,
            ref valueBuffer,
            ref wordBuffer,
            states,
            transparentMasks,
            clearStates: true,
            clearTransparentMasks: true,
            ref valueCursor,
            ref wordCursor,
            ref stateCursor);
    }

    private static SectionPrerenderDescriptor BuildSectionRepresentation<
        TValueBuffer,
        TWordBuffer>(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex,
        SectionSummary summary,
        ref TValueBuffer values,
        ref TWordBuffer words,
        Span<ulong> states,
        Span<ulong> transparentMasks,
        bool clearStates,
        bool clearTransparentMasks,
        ref int valueCursor,
        ref int wordCursor,
        ref int stateCursor)
        where TValueBuffer : ISectionInitializationBuffer<ushort>, allows ref struct
        where TWordBuffer : ISectionInitializationBuffer<uint>, allows ref struct
    {
        int valueStart = valueCursor;
        int wordStart = wordCursor;
        int stateStart = stateCursor;
        ReadOnlySpan<ushort> sectionRows = GatherSectionRows(cells, sectionIndex);
        SectionPrerenderDescriptor descriptor = CreateSectionLayout(
            sectionRows,
            sectionIndex,
            summary,
            ref valueCursor,
            ref wordCursor,
            ref stateCursor);
        if (values.Length != valueCursor - valueStart)
        {
            throw new ArgumentException(
                "The value range does not match the classified representation.",
                nameof(values));
        }

        if (words.Length != wordCursor - wordStart)
        {
            throw new ArgumentException(
                "The word range does not match the classified representation.",
                nameof(words));
        }

        if (states.Length != stateCursor - stateStart)
        {
            throw new ArgumentException(
                "The state range does not match the classified representation.",
                nameof(states));
        }

        SectionPrerenderDescriptor relative = RebaseSectionLayout(
            descriptor,
            valueStart,
            wordStart,
            stateStart);
        PopulateSectionValuesAndWords(
            sectionRows,
            summary,
            relative,
            ref values,
            ref words);
        if (transparentMasks.IsEmpty)
        {
            PopulateSectionStateWords(
                sectionRows,
                relative,
                states,
                clearStates);
        }
        else
        {
            PopulateSectionStateWordsAndMasks(
                sectionRows,
                summary,
                relative,
                states,
                transparentMasks,
                clearStates,
                clearTransparentMasks);
        }

        values.Complete();
        words.Complete();
        return descriptor with
        {
            ContentTag = ComputeSectionContentTag(
                relative,
                ref values,
                ref words,
                states)
        };
    }

    public static void GetSectionStorageLengths(
        SectionSummary summary,
        out int valueLength,
        out int wordLength,
        out int stateLength)
    {
        valueLength = SectionValueCount(summary);
        wordLength = SectionWordCount(summary);
        stateLength = SectionStateWordCount(summary);
    }

    public static string VerifyAndHashSectionRepresentations(
        int chunkId,
        ReadOnlySpan<VoxelCell> cells,
        ReadOnlySpan<SectionSummary> summaries,
        ReadOnlySpan<SectionPrerenderDescriptor> descriptors,
        ReadOnlySpan<ushort> values,
        ReadOnlySpan<uint> words,
        ReadOnlySpan<ulong> states)
    {
        ValidateSectionRepresentationRanges(
            cells,
            summaries,
            descriptors,
            values,
            words,
            states);
        int valueCursor = 0;
        int wordCursor = 0;
        int stateCursor = 0;
        for (int sectionIndex = 0;
            // UGG override: UGG7001
            // Why: Every section of the chunk is verified, in index order, because each one's ranges start where the previous ones end.
            sectionIndex < VoxelMath.SectionsPerChunk;
            sectionIndex++)
        {
            SectionSummary summary = summaries[sectionIndex];
            int sectionStateStart = stateCursor;
            SectionPrerenderDescriptor expected = CreateSectionLayout(
                cells,
                sectionIndex,
                summary,
                ref valueCursor,
                ref wordCursor,
                ref stateCursor);
            SectionPrerenderDescriptor actual = descriptors[sectionIndex];
            if (actual with { ContentTag = 0 } != expected)
            {
                throw new InvalidDataException(
                    $"Section descriptor {sectionIndex} does not match its canonical representation layout.");
            }

            VerifySectionValuesAndWords(
                cells,
                sectionIndex,
                summary,
                actual,
                values,
                words);
            VerifySectionStates(
                cells,
                sectionIndex,
                actual,
                states,
                sectionStateStart,
                stateCursor - sectionStateStart);
            int contentTag = ComputeSectionContentTag(
                actual with { ContentTag = 0 },
                values,
                words,
                states);
            if (actual.ContentTag != contentTag)
            {
                throw new InvalidDataException(
                    $"Section descriptor {sectionIndex} content tag is stale.");
            }
        }

        if (valueCursor != values.Length
            || wordCursor != words.Length
            || stateCursor != states.Length)
        {
            throw new InvalidDataException(
                "Section prerender verification did not consume every typed value.");
        }

        using CanonicalHashAccumulator hash = new();
        hash.AddString("voxel-section-prerender-v1");
        hash.AddInt32(chunkId);
        hash.AddInt32(descriptors.Length);
        foreach (ref readonly var indexValue in descriptors)
        {
            AddSectionDescriptor(hash, indexValue);
        }

        hash.AddInt32(values.Length);
        foreach (ref readonly var indexValue in values)
        {
            hash.AddUInt16(indexValue);
        }

        hash.AddInt32(words.Length);
        foreach (ref readonly var indexValue in words)
        {
            hash.AddInt32(unchecked((int)indexValue));
        }

        hash.AddInt32(states.Length);
        foreach (ref readonly var indexValue in states)
        {
            hash.AddInt64(unchecked((long)indexValue));
        }

        return hash.Complete();
    }

    public static void VerifySectionRepresentation(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex,
        SectionSummary summary,
        SectionPrerenderDescriptor actual,
        ReadOnlySpan<ushort> values,
        ReadOnlySpan<uint> words,
        ReadOnlySpan<ulong> states,
        ref int valueCursor,
        ref int wordCursor,
        ref int stateCursor)
    {
        int valueStart = valueCursor;
        int wordStart = wordCursor;
        int stateStart = stateCursor;
        SectionPrerenderDescriptor expected = CreateSectionLayout(
            cells,
            sectionIndex,
            summary,
            ref valueCursor,
            ref wordCursor,
            ref stateCursor);
        if (actual with { ContentTag = 0 } != expected)
        {
            throw new InvalidDataException(
                $"Section descriptor {sectionIndex} does not match its canonical representation layout.");
        }

        if (values.Length != valueCursor - valueStart
            || words.Length != wordCursor - wordStart
            || states.Length != stateCursor - stateStart)
        {
            throw new InvalidDataException(
                $"Section {sectionIndex} storage does not match its canonical representation.");
        }

        SectionPrerenderDescriptor relative = RebaseSectionLayout(
            actual,
            valueStart,
            wordStart,
            stateStart);
        VerifySectionValuesAndWords(
            cells,
            sectionIndex,
            summary,
            relative,
            values,
            words);
        VerifySectionStates(
            cells,
            sectionIndex,
            relative,
            states,
            0,
            states.Length);
        int contentTag = ComputeSectionContentTag(
            relative with { ContentTag = 0 },
            values,
            words,
            states);
        if (actual.ContentTag != contentTag)
        {
            throw new InvalidDataException(
                $"Section descriptor {sectionIndex} content tag is stale.");
        }
    }

    public static void AddSectionDescriptorEvidence(
        CanonicalHashAccumulator hash,
        SectionPrerenderDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(hash);
        AddSectionDescriptor(hash, descriptor);
    }

    public static string CombineChunkEvidence(
        string sectionEvidenceHash,
        string transparentMaskEvidenceHash,
        string outputEvidenceHash)
    {
        using CanonicalHashAccumulator hash = new();
        hash.AddString("voxel-pressure-chunk-v3");
        hash.AddString(sectionEvidenceHash);
        hash.AddString(transparentMaskEvidenceHash);
        hash.AddString(outputEvidenceHash);
        return hash.Complete();
    }

    public static string HashTransparentMasks(
        int chunkId,
        ReadOnlySpan<ulong> masks)
    {
        using CanonicalHashAccumulator hash = new();
        hash.AddString("voxel-transparent-masks-v1");
        hash.AddInt32(chunkId);
        hash.AddInt32(masks.Length);
        foreach (ref readonly ulong value in masks)
        {
            hash.AddInt64(unchecked((long)value));
        }

        return hash.Complete();
    }

    public static void PopulateFaceRecords(
        ReadOnlySpan<VoxelCell> cells,
        ReadOnlySpan<SectionPrerenderDescriptor> sections,
        PressureChunkShape shape,
        Span<FaceRecord> records)
    {
        // UGG override: UGG7001
        // Why: A chunk with no face records still has a buffer of one record, so one is the expected length then.
        if (records.Length != Math.Max(1, shape.RecordCount))
        {
            throw new ArgumentException("The face record buffer does not match the derived pressure shape.", nameof(records));
        }

        if (sections.Length != VoxelMath.SectionsPerChunk)
        {
            throw new ArgumentException(
                "The face-record stage requires every section prerender descriptor.",
                nameof(sections));
        }

        ReadOnlySpan<BlockTypeDescriptor> types = VoxelMath.BlockTypes;
        ReadOnlySpan<byte> typeIndexById = VoxelMath.TypeIndexById;
        ReadOnlySpan<int> stageBytesByType = PressureStageBytesByType;
        ReadOnlySpan<bool> transparentById = VoxelMath.TransparentById;

        // Each section's bits of the record stage mask, read once.
        // UGG override: UGG7001
        // Why: One entry of record stage-mask bits for each section of the chunk, few enough to keep on the stack.
        Span<int> sectionStageBits = stackalloc int[VoxelMath.SectionsPerChunk];
        // UGG override: UGG7001
        // Why: One empty flag for each section of the chunk, few enough to keep on the stack.
        Span<bool> sectionEmpty = stackalloc bool[VoxelMath.SectionsPerChunk];
        for (int index = 0; index < sections.Length; index++)
        {
            ref readonly SectionPrerenderDescriptor section = ref sections[index];
            // UGG override: UGG7001
            // Why: The section's kind starts at bit 8 of the mask and the low twenty bits of its content tag at bit 12.
            sectionStageBits[index] = unchecked(
                ((int)section.Kind << 8)
                | ((section.ContentTag & 0x000F_FFFF) << 12));
            sectionEmpty[index] = section.Kind == SectionRepresentationKind.Empty;
        }

        // Visibility of eight cells at a time goes into a bit set without
        // branching; only the visible cells are then visited.
        // UGG override: UGG7001
        // Why: Faces are scanned eight cells to a bit group, a choice of this loop alone.
        const int GroupCells = 8;
        int opaque = 0;
        int transparent = 0;
        for (int group = 0; group < cells.Length; group += GroupCells)
        {
            ReadOnlySpan<VoxelCell> block = cells.Slice(
                group,
                Math.Min(GroupCells, cells.Length - group));
            uint visible = 0;
            for (int index = 0; index < block.Length; index++)
            {
                visible |= (block[index].FaceMask != 0 ? 1u : 0u) << index;
            }

            while (visible != 0)
            {
                int index = BitOperations.TrailingZeroCount(visible);
                visible &= visible - 1;
                ref readonly VoxelCell source = ref block[index];
                int blockId = source.BlockId;
                int typeIndex = typeIndexById[blockId];
                ref readonly BlockTypeDescriptor type = ref types[typeIndex];
                if (type.Id != blockId)
                {
                    _ = VoxelMath.RegisteredType(blockId);
                }

                if (sectionEmpty[source.Section])
                {
                    throw new InvalidDataException(
                        "A visible face referenced an empty section representation.");
                }

                FaceRecord record = new(
                    group + index,
                    blockId,
                    source.FaceMask,
                    type.PayloadBytes,
                    type.Alignment,
                    unchecked(type.StageMask | sectionStageBits[source.Section]),
                    stageBytesByType[typeIndex]);
                if (transparentById[blockId])
                {
                    records[
                        shape.OpaqueRecordCount
                        + transparent++] = record;
                }
                else
                {
                    records[opaque++] = record;
                }
            }
        }

        if (opaque != shape.OpaqueRecordCount
            || transparent != shape.TransparentRecordCount)
        {
            throw new InvalidDataException(
                "Face record materialization disagrees with pressure classification.");
        }
    }

    public static void BuildTransparentMasks(
        ReadOnlySpan<VoxelCell> cells,
        ReadOnlySpan<SectionSummary> sectionSummaries,
        Span<ulong> masks)
    {
        int offset = 0;
        masks.Clear();
        for (int section = 0;
            section < sectionSummaries.Length;
            section++)
        {
            int expectedWords = checked(
                sectionSummaries[section].TransparentIds
                    * VoxelMath.TransparentMaskWordsPerId);
            int written = VoxelMath.BuildTransparentMasks(
                cells,
                section,
                sectionSummaries[section].TransparentTypeMask,
                masks.Slice(offset, expectedWords));
            if (written
                != sectionSummaries[section].TransparentIds)
            {
                throw new InvalidDataException(
                    "Transparent mask emission disagrees with pressure classification.");
            }

            offset += expectedWords;
        }

        if (offset != masks.Length)
        {
            throw new InvalidDataException(
                "Transparent mask materialization did not fill its logical range.");
        }
    }

    public static int PackStream(
        int seed,
        ReadOnlySpan<FaceRecord> records,
        Span<Vertex> vertices,
        Span<int> indices,
        Span<PayloadSlice> slices,
        GpuStageBuffers stages)
    {
        int vertexCount = 0;
        int indexCount = 0;
        int sliceCount = 0;
        int enabledStageBytes = 0;
        // UGG override: UGG7001
        // Why: One record counter for each of the five stage sizes; it places each face in its stage and is checked at the end.
        Span<int> stageCursors = stackalloc int[5];
        foreach (ref readonly var recordIndexValue in records)
        {
            ref readonly FaceRecord record =
                ref recordIndexValue;
            int stageClass = StageClassIndex(record.StageBytes);
            int payloadSeed = unchecked(
                seed
                + record.CellIndex * 11
                + record.BlockId * 37
                + record.StageMask * 13);
            FaceVertexOrigin origin = new(record.CellIndex, record.BlockId);
            uint remainingFaces =
                unchecked((uint)record.Mask) & 0b11_1111u;
            while (remainingFaces != 0)
            {
                int face = BitOperations.TrailingZeroCount(
                    remainingFaces);
                remainingFaces &= remainingFaces - 1;
                int stageOffset = checked(
                    stageCursors[stageClass] * record.StageBytes);
                Span<byte> stage = stages.GetStage(
                    record.StageBytes,
                    stageOffset);
                stageCursors[stageClass]++;
                int cursor = 0;
                enabledStageBytes = checked(
                    enabledStageBytes
                    + WritePayload(
                        stage,
                        record.PayloadBytes,
                        payloadSeed,
                        record.StageMask));
                cursor = record.PayloadBytes;

                int vertexOffset = vertexCount;
                Span<Vertex> faceVertices = vertices.Slice(
                    vertexOffset,
                    VoxelMath.VerticesPerFace);
                // UGG override: UGG4002
                // Why: A vertex is six integers, and the face vertex writer fills integers, so the vertex span is viewed as integers.
                WriteFaceVertices(
                    face,
                    origin,
                    MemoryMarshal.Cast<Vertex, int>(faceVertices));
                vertexCount += VoxelMath.VerticesPerFace;

                WriteVertices(
                    faceVertices,
                    stage,
                    ref cursor);
                int indexOffset = indexCount;
                Span<int> faceIndices = indices.Slice(
                    indexOffset,
                    VoxelMath.IndicesPerFace);
                WriteFaceIndices(
                    vertexOffset,
                    faceIndices);
                indexCount += VoxelMath.IndicesPerFace;

                WriteInt32Values(
                    faceIndices,
                    stage,
                    ref cursor);
                stage[cursor..].Clear();
                slices[sliceCount++] = new PayloadSlice(
                    stageOffset,
                    record.StageBytes,
                    record.Alignment,
                    record.StageMask,
                    record.BlockId,
                    record.CellIndex);
            }
        }

        if (vertexCount != vertices.Length
            || indexCount != indices.Length
            || sliceCount != slices.Length
            || stageCursors[0] != stages.Stage160.Length
            || stageCursors[1] != stages.Stage168.Length
            || stageCursors[2] != stages.Stage176.Length
            || stageCursors[3] != stages.Stage192.Length
            || stageCursors[4] != stages.Stage224.Length)
        {
            throw new InvalidDataException(
                "Pressure packing did not fill every exact output range.");
        }

        return enabledStageBytes;
    }

    public static void PackAliasedScatterStream(
        ReadOnlySpan<FaceRecord> records,
        Span<Vertex> vertices,
        Span<int> indices,
        Span<PayloadSlice> slices)
    {
        if (vertices.Length % VoxelMath.VerticesPerFace != 0
            || indices.Length % VoxelMath.IndicesPerFace != 0
            || vertices.Length / VoxelMath.VerticesPerFace
                != slices.Length
            || indices.Length / VoxelMath.IndicesPerFace
                != slices.Length)
        {
            throw new InvalidDataException(
                "Aliased scatter packing did not receive exact output ranges.");
        }

        int vertexCount = 0;
        int indexCount = 0;
        int sliceCount = 0;
        // UGG override: UGG7001
        // Why: One byte offset for each of the five stage sizes, giving where the next face of that size starts.
        Span<int> stageCursors = stackalloc int[5];
        // UGG override: UGG4002
        // Why: A vertex is six integers, so the vertex span is viewed as integers that are written directly.
        Span<int> vertexInts = MemoryMarshal.Cast<Vertex, int>(vertices);
        ref PayloadSlice sliceBase = ref MemoryMarshal.GetReference(slices);
        foreach (ref readonly var recordIndexValue in records)
        {
            ref readonly FaceRecord record =
                ref recordIndexValue;
            int stageClass = StageClassIndex(
                record.StageBytes);
            FaceVertexOrigin origin = new(record.CellIndex, record.BlockId);
            uint remainingFaces =
                unchecked((uint)record.Mask) & 0b11_1111u;
            while (remainingFaces != 0)
            {
                int face = BitOperations.TrailingZeroCount(
                    remainingFaces);
                remainingFaces &= remainingFaces - 1;
                if (vertexCount > vertices.Length
                        - VoxelMath.VerticesPerFace
                    || indexCount > indices.Length
                        - VoxelMath.IndicesPerFace
                    || sliceCount >= slices.Length)
                {
                    throw new InvalidDataException(
                        "Aliased scatter packing exceeded its output ranges.");
                }

                int stageOffset = stageCursors[stageClass];
                stageCursors[stageClass] = checked(
                    stageOffset + record.StageBytes);

                int vertexOffset = vertexCount;
                WriteFaceVertices(
                    face,
                    origin,
                    vertexInts.Slice(
                        vertexOffset * VertexInts,
                        VoxelMath.VerticesPerFace * VertexInts));
                vertexCount += VoxelMath.VerticesPerFace;

                WriteFaceIndices(
                    vertexOffset,
                    indices.Slice(indexCount, VoxelMath.IndicesPerFace));
                indexCount += VoxelMath.IndicesPerFace;

                Unsafe.Add(ref sliceBase, sliceCount++) = new PayloadSlice(
                    stageOffset,
                    record.StageBytes,
                    record.Alignment,
                    record.StageMask,
                    record.BlockId,
                    record.CellIndex);
            }
        }

        if (vertexCount != vertices.Length
            || indexCount != indices.Length
            || sliceCount != slices.Length)
        {
            throw new InvalidDataException(
                "Aliased scatter packing did not fill every output range.");
        }
    }

    // UGG override: UGG7001
    // Why: Stages are identified by their record size in bytes; 160 is the smallest stage size. Stages are identified by their record size in bytes; 168 is the second stage size. Stages are identified by their record size in bytes; 176 is the third stage size. Stages are identified by their record size in bytes; 192 is the fourth stage size. Stages are identified by their record size in bytes; 224 is the largest stage size. The 168-byte stage uses cursor index 1; the indices run from 0 to 4 in order of stage size. The 176-byte stage uses cursor index 2; the indices run from 0 to 4 in order of stage size. The 192-byte stage uses cursor index 3; the indices run from 0 to 4 in order of stage size. The 224-byte stage uses cursor index 4, the last of the five stage indices.
    private static int StageClassIndex(int stageBytes) =>
        stageBytes switch
        {
            160 => 0,
            168 => 1,
            176 => 2,
            192 => 3,
            224 => 4,
            _ => throw new ArgumentOutOfRangeException(
                nameof(stageBytes),
                stageBytes,
                "The GPU stage size is not registered.")
        };

    public static int PackStream<
        TVertexBuffer,
        TIndexBuffer,
        TSliceBuffer,
        TUploadBuffer>(
        int seed,
        ReadOnlySpan<FaceRecord> records,
        ref TVertexBuffer vertices,
        ref TIndexBuffer indices,
        ref TSliceBuffer slices,
        ref TUploadBuffer upload)
        where TVertexBuffer : IOutputInitializationBuffer<Vertex>, allows ref struct
        where TIndexBuffer : IOutputInitializationBuffer<int>, allows ref struct
        where TSliceBuffer : IOutputInitializationBuffer<PayloadSlice>, allows ref struct
        where TUploadBuffer : IOutputInitializationBuffer<byte>, allows ref struct
    {
        int vertexCount = 0;
        int indexCount = 0;
        int sliceCount = 0;
        int offset = 0;
        int enabledStageBytes = 0;
        Span<Vertex> faceVertices =
            stackalloc Vertex[VoxelMath.VerticesPerFace];
        Span<int> faceIndices =
            stackalloc int[VoxelMath.IndicesPerFace];
        Span<byte> faceUpload =
            stackalloc byte[MaximumPressureStageBytesPerFace];
        foreach (ref readonly var recordIndexValue in records)
        {
            ref readonly FaceRecord record = ref recordIndexValue;
            int payloadSeed = unchecked(
                seed
                + record.CellIndex * 11
                + record.BlockId * 37
                + record.StageMask * 13);
            int x = record.CellIndex % VoxelMath.ChunkDimension;
            int yz = record.CellIndex / VoxelMath.ChunkDimension;
            int y = yz % VoxelMath.ChunkDimension;
            int z = yz / VoxelMath.ChunkDimension;
            uint remainingFaces =
                unchecked((uint)record.Mask) & 0b11_1111u;
            while (remainingFaces != 0)
            {
                int face = BitOperations.TrailingZeroCount(
                    remainingFaces);
                remainingFaces &= remainingFaces - 1;
                int alignedOffset = VoxelMath.AlignUp(offset, record.Alignment);
                upload.Fill(offset, alignedOffset - offset, 0);
                offset = alignedOffset;
                if (record.StageBytes > faceUpload.Length)
                {
                    throw new InvalidDataException(
                        "The face upload range exceeds the registered runtime stage bound.");
                }

                Span<byte> stage = faceUpload[..record.StageBytes];
                int cursor = 0;
                enabledStageBytes = checked(
                    enabledStageBytes
                    + WritePayload(
                        stage,
                        record.PayloadBytes,
                        payloadSeed,
                        record.StageMask));
                cursor = record.PayloadBytes;

                int vertexOffset = vertexCount;
                WriteFaceVertices(
                    x,
                    y,
                    z,
                    record.BlockId,
                    face,
                    faceVertices);

                WriteVertices(
                    faceVertices,
                    stage,
                    ref cursor);
                vertices.Write(vertexCount, faceVertices);
                vertexCount += faceVertices.Length;
                WriteFaceIndices(
                    vertexOffset,
                    faceIndices);

                WriteInt32Values(
                    faceIndices,
                    stage,
                    ref cursor);
                indices.Write(indexCount, faceIndices);
                indexCount += faceIndices.Length;
                stage[cursor..].Clear();
                upload.Write(offset, stage);
                slices.Write(
                    sliceCount++,
                    new PayloadSlice(
                        offset,
                        record.StageBytes,
                        record.Alignment,
                        record.StageMask,
                        record.BlockId,
                        record.CellIndex));
                offset = checked(offset + record.StageBytes);
            }
        }

        if (vertexCount != vertices.Length
            || indexCount != indices.Length
            || sliceCount != slices.Length
            || offset != upload.Length)
        {
            throw new InvalidDataException("Pressure packing did not fill every exact output range.");
        }

        return enabledStageBytes;
    }

    public static PressureOutputEvidence VerifyAndHashOutput(
        int seed,
        ReadOnlySpan<FaceRecord> opaqueRecords,
        ReadOnlySpan<Vertex> opaqueVertices,
        ReadOnlySpan<int> opaqueIndices,
        ReadOnlySpan<PayloadSlice> opaqueSlices,
        ReadOnlySpan<FaceRecord> transparentRecords,
        ReadOnlySpan<Vertex> transparentVertices,
        ReadOnlySpan<int> transparentIndices,
        ReadOnlySpan<PayloadSlice> transparentSlices,
        GpuStageBuffers opaqueStages,
        GpuStageBuffers transparentStages)
    {
        VerifyTypedStream(
            opaqueRecords,
            opaqueVertices,
            opaqueIndices);
        VerifyTypedStream(
            transparentRecords,
            transparentVertices,
            transparentIndices);
        VerifyRetainedStream(
            seed,
            opaqueRecords,
            opaqueSlices,
            opaqueStages);
        VerifyRetainedStream(
            seed,
            transparentRecords,
            transparentSlices,
            transparentStages);
        int opaqueUploadLength = SumStageLengths(opaqueSlices);
        int transparentUploadLength =
            SumStageLengths(transparentSlices);
        string complete = ComputeTypedOutputHash(
            opaqueVertices,
            opaqueIndices,
            opaqueSlices,
            transparentVertices,
            transparentIndices,
            transparentSlices,
            opaqueStages,
            transparentStages);
        return new PressureOutputEvidence(
            complete,
            opaqueVertices.Length,
            opaqueIndices.Length,
            opaqueSlices.Length,
            opaqueUploadLength,
            transparentVertices.Length,
            transparentIndices.Length,
            transparentSlices.Length,
            transparentUploadLength);
    }

    public static PressureOutputEvidence VerifyAndHashScatterOutput(
        int seed,
        ReadOnlySpan<byte> payloadPatterns,
        ReadOnlySpan<FaceRecord> opaqueRecords,
        ReadOnlySpan<Vertex> opaqueVertices,
        ReadOnlySpan<int> opaqueIndices,
        ReadOnlySpan<PayloadSlice> opaqueSlices,
        ReadOnlySpan<FaceRecord> transparentRecords,
        ReadOnlySpan<Vertex> transparentVertices,
        ReadOnlySpan<int> transparentIndices,
        ReadOnlySpan<PayloadSlice> transparentSlices)
    {
        ValidatePayloadPatternTable(payloadPatterns);
        VerifyTypedStream(
            opaqueRecords,
            opaqueVertices,
            opaqueIndices);
        VerifyTypedStream(
            transparentRecords,
            transparentVertices,
            transparentIndices);
        VerifyScatterRetainedStream(
            seed,
            opaqueRecords,
            opaqueSlices,
            payloadPatterns);
        VerifyScatterRetainedStream(
            seed,
            transparentRecords,
            transparentSlices,
            payloadPatterns);
        int opaqueUploadLength = SumStageLengths(
            opaqueSlices);
        int transparentUploadLength = SumStageLengths(
            transparentSlices);
        string complete = ComputeScatterOutputHash(
            seed,
            payloadPatterns,
            opaqueRecords,
            opaqueVertices,
            opaqueIndices,
            opaqueSlices,
            transparentRecords,
            transparentVertices,
            transparentIndices,
            transparentSlices);
        return new PressureOutputEvidence(
            complete,
            opaqueVertices.Length,
            opaqueIndices.Length,
            opaqueSlices.Length,
            opaqueUploadLength,
            transparentVertices.Length,
            transparentIndices.Length,
            transparentSlices.Length,
            transparentUploadLength);
    }

    public static PressureOutputEvidence DescribeOutput(
        PressureChunkShape shape) =>
        new(
            string.Empty,
            checked(
                shape.OpaqueFaceCount
                * VoxelMath.VerticesPerFace),
            checked(
                shape.OpaqueFaceCount
                * VoxelMath.IndicesPerFace),
            shape.OpaqueFaceCount,
            shape.OpaqueUploadBytes,
            checked(
                shape.TransparentFaceCount
                * VoxelMath.VerticesPerFace),
            checked(
                shape.TransparentFaceCount
                * VoxelMath.IndicesPerFace),
            shape.TransparentFaceCount,
            shape.TransparentUploadBytes);

    public static PressureOutputEvidence VerifyRetainedOutput(
        PressureOutputEvidence expected,
        int seed,
        ReadOnlySpan<FaceRecord> opaqueRecords,
        ReadOnlySpan<Vertex> opaqueVertices,
        ReadOnlySpan<int> opaqueIndices,
        ReadOnlySpan<PayloadSlice> opaqueSlices,
        ReadOnlySpan<FaceRecord> transparentRecords,
        ReadOnlySpan<Vertex> transparentVertices,
        ReadOnlySpan<int> transparentIndices,
        ReadOnlySpan<PayloadSlice> transparentSlices,
        GpuStageBuffers opaqueStages,
        GpuStageBuffers transparentStages)
    {
        ValidateRetainedOutputLengths(
            expected,
            opaqueVertices,
            opaqueIndices,
            opaqueSlices,
            transparentVertices,
            transparentIndices,
            transparentSlices);

        VerifyTypedStream(
            opaqueRecords,
            opaqueVertices,
            opaqueIndices);
        VerifyTypedStream(
            transparentRecords,
            transparentVertices,
            transparentIndices);
        VerifyRetainedStream(
            seed,
            opaqueRecords,
            opaqueSlices,
            opaqueStages);
        VerifyRetainedStream(
            seed,
            transparentRecords,
            transparentSlices,
            transparentStages);
        string retainedHash = ComputeTypedOutputHash(
            opaqueVertices,
            opaqueIndices,
            opaqueSlices,
            transparentVertices,
            transparentIndices,
            transparentSlices,
            opaqueStages,
            transparentStages);
        if (expected.CompleteHash.Length != 0
            && !string.Equals(
                retainedHash,
                expected.CompleteHash,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "Retained output values changed before the upload consumer boundary.");
        }

        return expected with { CompleteHash = retainedHash };
    }

    public static PressureOutputEvidence VerifyRetainedScatterOutput(
        PressureOutputEvidence expected,
        int seed,
        ReadOnlySpan<byte> payloadPatterns,
        ReadOnlySpan<FaceRecord> opaqueRecords,
        ReadOnlySpan<Vertex> opaqueVertices,
        ReadOnlySpan<int> opaqueIndices,
        ReadOnlySpan<PayloadSlice> opaqueSlices,
        ReadOnlySpan<FaceRecord> transparentRecords,
        ReadOnlySpan<Vertex> transparentVertices,
        ReadOnlySpan<int> transparentIndices,
        ReadOnlySpan<PayloadSlice> transparentSlices)
    {
        ValidateRetainedOutputLengths(
            expected,
            opaqueVertices,
            opaqueIndices,
            opaqueSlices,
            transparentVertices,
            transparentIndices,
            transparentSlices);
        ValidatePayloadPatternTable(payloadPatterns);
        VerifyTypedStream(
            opaqueRecords,
            opaqueVertices,
            opaqueIndices);
        VerifyTypedStream(
            transparentRecords,
            transparentVertices,
            transparentIndices);
        VerifyScatterRetainedStream(
            seed,
            opaqueRecords,
            opaqueSlices,
            payloadPatterns);
        VerifyScatterRetainedStream(
            seed,
            transparentRecords,
            transparentSlices,
            payloadPatterns);

        string retainedHash = ComputeScatterOutputHash(
            seed,
            payloadPatterns,
            opaqueRecords,
            opaqueVertices,
            opaqueIndices,
            opaqueSlices,
            transparentRecords,
            transparentVertices,
            transparentIndices,
            transparentSlices);
        if (expected.CompleteHash.Length != 0
            && !string.Equals(
                retainedHash,
                expected.CompleteHash,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "Retained scatter output changed before upload.");
        }

        return expected with { CompleteHash = retainedHash };
    }

    private static void ValidateRetainedOutputLengths(
        PressureOutputEvidence expected,
        ReadOnlySpan<Vertex> opaqueVertices,
        ReadOnlySpan<int> opaqueIndices,
        ReadOnlySpan<PayloadSlice> opaqueSlices,
        ReadOnlySpan<Vertex> transparentVertices,
        ReadOnlySpan<int> transparentIndices,
        ReadOnlySpan<PayloadSlice> transparentSlices)
    {
        if (opaqueVertices.Length != expected.OpaqueVertexLength
            || opaqueIndices.Length != expected.OpaqueIndexLength
            || opaqueSlices.Length != expected.OpaqueSliceLength
            || transparentVertices.Length
                != expected.TransparentVertexLength
            || transparentIndices.Length
                != expected.TransparentIndexLength
            || transparentSlices.Length != expected.TransparentSliceLength
            || SumStageLengths(opaqueSlices)
                != expected.OpaqueUploadLength
            || SumStageLengths(transparentSlices)
                != expected.TransparentUploadLength)
        {
            throw new InvalidDataException(
                "Retained output lengths changed before the upload consumer boundary.");
        }
    }

    private static void ValidatePayloadPatternTable(
        ReadOnlySpan<byte> payloadPatterns)
    {
        if (payloadPatterns.Length
            != PayloadPatternTableBytes)
        {
            throw new InvalidDataException(
                "The aliased payload pattern table has an invalid length.");
        }
    }

    private static int SumStageLengths(
        ReadOnlySpan<PayloadSlice> slices)
    {
        int length = 0;
        foreach (ref readonly var indexValue in slices)
        {
            length = checked(length + indexValue.Length);
        }

        return length;
    }

    private static void ValidateStageCoverage(
        ReadOnlySpan<PayloadSlice> slices,
        GpuStageBuffers stages)
    {
        // UGG override: UGG7001
        // Why: One expected byte offset for each of the five stage sizes, used to check that the slices follow without gaps.
        Span<int> cursors = stackalloc int[5];
        foreach (ref readonly var indexValue in slices)
        {
            PayloadSlice slice = indexValue;
            BlockTypeDescriptor type =
                VoxelMath.BlockTypeForId(slice.BlockId);
            int stageBytes = PressureStageBytes(type);
            int stageClass = StageClassIndex(stageBytes);
            if (slice.Length != stageBytes
                || slice.Alignment != type.Alignment
                || slice.Offset != cursors[stageClass])
            {
                throw new InvalidDataException(
                    "The GPU stage descriptor does not match its typed stream.");
            }

            _ = stages.GetStage(stageBytes, slice.Offset);
            cursors[stageClass] = checked(
                cursors[stageClass] + stageBytes);
        }

        if (cursors[0] != stages.GetAllBytes(160).Length
            || cursors[1] != stages.GetAllBytes(168).Length
            || cursors[2] != stages.GetAllBytes(176).Length
            || cursors[3] != stages.GetAllBytes(192).Length
            || cursors[4] != stages.GetAllBytes(224).Length)
        {
            throw new InvalidDataException(
                "The typed GPU streams contain trailing or missing records.");
        }
    }

    private static string ComputeTypedOutputHash(
        ReadOnlySpan<Vertex> opaqueVertices,
        ReadOnlySpan<int> opaqueIndices,
        ReadOnlySpan<PayloadSlice> opaqueSlices,
        ReadOnlySpan<Vertex> transparentVertices,
        ReadOnlySpan<int> transparentIndices,
        ReadOnlySpan<PayloadSlice> transparentSlices,
        GpuStageBuffers opaqueStages,
        GpuStageBuffers transparentStages)
    {
        using CanonicalHashAccumulator hash = new();
        hash.AddString("voxel-pressure-typed-output-v1");
        hash.AddVertices(opaqueVertices);
        hash.AddInt32Values(opaqueIndices);
        hash.AddPayloadSlices(opaqueSlices);
        AddStageBuffers(hash, opaqueStages);
        hash.AddVertices(transparentVertices);
        hash.AddInt32Values(transparentIndices);
        hash.AddPayloadSlices(transparentSlices);
        AddStageBuffers(hash, transparentStages);
        return hash.Complete();
    }

    private static string ComputeScatterOutputHash(
        int seed,
        ReadOnlySpan<byte> payloadPatterns,
        ReadOnlySpan<FaceRecord> opaqueRecords,
        ReadOnlySpan<Vertex> opaqueVertices,
        ReadOnlySpan<int> opaqueIndices,
        ReadOnlySpan<PayloadSlice> opaqueSlices,
        ReadOnlySpan<FaceRecord> transparentRecords,
        ReadOnlySpan<Vertex> transparentVertices,
        ReadOnlySpan<int> transparentIndices,
        ReadOnlySpan<PayloadSlice> transparentSlices)
    {
        using CanonicalHashAccumulator hash = new();
        hash.AddString("voxel-pressure-typed-output-v1");
        hash.AddVertices(opaqueVertices);
        hash.AddInt32Values(opaqueIndices);
        hash.AddPayloadSlices(opaqueSlices);
        AddScatterStageBuffers(
            hash,
            seed,
            payloadPatterns,
            opaqueRecords,
            opaqueVertices,
            opaqueIndices);
        hash.AddVertices(transparentVertices);
        hash.AddInt32Values(transparentIndices);
        hash.AddPayloadSlices(transparentSlices);
        AddScatterStageBuffers(
            hash,
            seed,
            payloadPatterns,
            transparentRecords,
            transparentVertices,
            transparentIndices);
        return hash.Complete();
    }

    private static void AddScatterStageBuffers(
        CanonicalHashAccumulator hash,
        int seed,
        ReadOnlySpan<byte> payloadPatterns,
        ReadOnlySpan<FaceRecord> records,
        ReadOnlySpan<Vertex> vertices,
        ReadOnlySpan<int> indices)
    {
        AddScatterStageBuffer(
            hash,
            seed,
            payloadPatterns,
            records,
            vertices,
            indices,
            160);
        AddScatterStageBuffer(
            hash,
            seed,
            payloadPatterns,
            records,
            vertices,
            indices,
            168);
        AddScatterStageBuffer(
            hash,
            seed,
            payloadPatterns,
            records,
            vertices,
            indices,
            176);
        AddScatterStageBuffer(
            hash,
            seed,
            payloadPatterns,
            records,
            vertices,
            indices,
            192);
        AddScatterStageBuffer(
            hash,
            seed,
            payloadPatterns,
            records,
            vertices,
            indices,
            224);
    }

    private static void AddScatterStageBuffer(
        CanonicalHashAccumulator hash,
        int seed,
        ReadOnlySpan<byte> payloadPatterns,
        ReadOnlySpan<FaceRecord> records,
        ReadOnlySpan<Vertex> vertices,
        ReadOnlySpan<int> indices,
        int stageBytes)
    {
        long stageLength = 0;
        foreach (ref readonly var recordIndexValue in records)
        {
            ref readonly FaceRecord record =
                ref recordIndexValue;
            if (record.StageBytes == stageBytes)
            {
                stageLength = checked(
                    stageLength
                    + (long)VoxelMath.FaceCount(record.Mask)
                        * stageBytes);
            }
        }

        hash.BeginByteSequence(stageLength);
        Span<byte> zeroPadding =
            stackalloc byte[MaximumPressureStageBytesPerFace];
        zeroPadding.Clear();
        int faceOffset = 0;
        foreach (ref readonly var recordIndexValue in records)
        {
            ref readonly FaceRecord record =
                ref recordIndexValue;
            int payloadSeed = unchecked(
                seed
                + record.CellIndex * 11
                + record.BlockId * 37
                + record.StageMask * 13);
            ReadOnlySpan<byte> payload =
                GetPayloadPattern(
                    payloadPatterns,
                    record.PayloadBytes,
                    payloadSeed,
                    record.StageMask);
            uint remainingFaces =
                unchecked((uint)record.Mask) & 0b11_1111u;
            while (remainingFaces != 0)
            {
                remainingFaces &= remainingFaces - 1;
                if (record.StageBytes == stageBytes)
                {
                    hash.AppendByteSequencePart(payload);
                    AppendScatterVertices(
                        hash,
                        vertices.Slice(
                            checked(
                                faceOffset
                                * VoxelMath.VerticesPerFace),
                            VoxelMath.VerticesPerFace));
                    AppendScatterIndices(
                        hash,
                        indices.Slice(
                            checked(
                                faceOffset
                                * VoxelMath.IndicesPerFace),
                            VoxelMath.IndicesPerFace));
                    int paddingLength = checked(
                        stageBytes
                        - record.PayloadBytes
                        - VoxelMath.VerticesPerFace
                            * VoxelMath.VertexBytes
                        - VoxelMath.IndicesPerFace
                            * VoxelMath.IndexBytes);
                    if (paddingLength < 0)
                    {
                        throw new InvalidDataException(
                            "A scatter stage has an invalid size.");
                    }

                    hash.AppendByteSequencePart(
                        zeroPadding[..paddingLength]);
                }

                faceOffset++;
            }
        }

        if (checked(
                faceOffset * VoxelMath.VerticesPerFace)
                != vertices.Length
            || checked(
                faceOffset * VoxelMath.IndicesPerFace)
                != indices.Length)
        {
            throw new InvalidDataException(
                "The scatter upload ranges do not match.");
        }
    }

    private static void AppendScatterVertices(
        CanonicalHashAccumulator hash,
        ReadOnlySpan<Vertex> values)
    {
        if (BitConverter.IsLittleEndian)
        {
            hash.AppendByteSequencePart(
                MemoryMarshal.AsBytes(values));
            return;
        }

        Span<byte> encoded = stackalloc byte[
            VoxelMath.VerticesPerFace
            * VoxelMath.VertexBytes];
        int offset = 0;
        WriteVertices(values, encoded, ref offset);
        hash.AppendByteSequencePart(encoded[..offset]);
    }

    private static void AppendScatterIndices(
        CanonicalHashAccumulator hash,
        ReadOnlySpan<int> values)
    {
        if (BitConverter.IsLittleEndian)
        {
            hash.AppendByteSequencePart(
                MemoryMarshal.AsBytes(values));
            return;
        }

        Span<byte> encoded = stackalloc byte[
            VoxelMath.IndicesPerFace
            * VoxelMath.IndexBytes];
        int offset = 0;
        WriteInt32Values(values, encoded, ref offset);
        hash.AppendByteSequencePart(encoded[..offset]);
    }

    private static void AddStageBuffers(
        CanonicalHashAccumulator hash,
        GpuStageBuffers stages)
    {
        hash.AddBytes(stages.GetAllBytes(160));
        hash.AddBytes(stages.GetAllBytes(168));
        hash.AddBytes(stages.GetAllBytes(176));
        hash.AddBytes(stages.GetAllBytes(192));
        hash.AddBytes(stages.GetAllBytes(224));
    }

    public static string ComputeProfileEvidenceHash(IReadOnlyList<PressureChunkEvidence> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        using CanonicalHashAccumulator hash = new();
        hash.AddString("voxel-pressure-evidence-v2");
        hash.AddInt32(chunks.Count);
        for (int index = 0; index < chunks.Count; index++)
        {
            PressureChunkEvidence chunk = chunks[index];
            hash.AddInt32(chunk.ChunkId);
            hash.AddInt64(chunk.SourceInputBytes);
            hash.AddInt64(chunk.LogicalDemandBytes);
            hash.AddInt32(chunk.OpaqueVertexLength);
            hash.AddInt32(chunk.OpaqueIndexLength);
            hash.AddInt32(chunk.OpaqueSliceLength);
            hash.AddInt32(chunk.OpaqueUploadLength);
            hash.AddInt32(chunk.TransparentVertexLength);
            hash.AddInt32(chunk.TransparentIndexLength);
            hash.AddInt32(chunk.TransparentSliceLength);
            hash.AddInt32(chunk.TransparentUploadLength);
            hash.AddInt32(chunk.SectionDescriptorLength);
            hash.AddInt32(chunk.SectionValueLength);
            hash.AddInt32(chunk.SectionWordLength);
            hash.AddInt32(chunk.SectionStateWordLength);
            hash.AddString(chunk.ExactEvidenceHash);
            hash.AddInt32(chunk.ExactVerificationPassed ? 1 : 0);
        }

        return hash.Complete();
    }

    private static int SectionValueCount(SectionSummary summary) =>
        summary.Kind switch
        {
            SectionRepresentationKind.Expanded => VoxelMath.CellsPerSection,
            SectionRepresentationKind.Packed
                or SectionRepresentationKind.MultiPacked => summary.DistinctIds,
            _ => 0
        };

    private static int SectionWordCount(SectionSummary summary)
    {
        if (summary.Kind is not (
            SectionRepresentationKind.Packed
            or SectionRepresentationKind.MultiPacked))
        {
            return 0;
        }

        return checked(
            PackedWordCount(summary.BitsPerIndex)
            + summary.TransparentIds * BoundaryFaceCount);
    }

    private static int SectionStateWordCount(SectionSummary summary) =>
        checked(
            (summary.OpaqueCount > 0
                ? OccupancyWordsPerSection + BoundaryWordsPerSection
                : 0)
            + (summary.TransparentCount > 0
                ? OccupancyWordsPerSection + BoundaryWordsPerSection
                : 0)
            + (summary.EmptyCount > 0 ? OccupancyWordsPerSection : 0));

    // UGG override: UGG7001
    // Why: Packed values are stored in words of 32 bits.
    private static int PackedWordCount(int bitsPerIndex) =>
        checked(
            (VoxelMath.CellsPerSection * bitsPerIndex + 31)
            / 32);

    private static void ValidateSectionRepresentationRanges(
        ReadOnlySpan<VoxelCell> cells,
        ReadOnlySpan<SectionSummary> summaries,
        ReadOnlySpan<SectionPrerenderDescriptor> descriptors,
        ReadOnlySpan<ushort> values,
        ReadOnlySpan<uint> words,
        ReadOnlySpan<ulong> states)
    {
        if (cells.Length != VoxelMath.CellsPerChunk)
        {
            throw new ArgumentException(
                "The cell range must cover one complete canonical chunk.",
                nameof(cells));
        }

        if (summaries.Length != VoxelMath.SectionsPerChunk)
        {
            throw new ArgumentException(
                "The summary range must cover one complete canonical chunk.",
                nameof(summaries));
        }

        if (descriptors.Length != VoxelMath.SectionsPerChunk)
        {
            throw new ArgumentException(
                "The descriptor range must cover one complete canonical chunk.",
                nameof(descriptors));
        }

        int expectedValues = 0;
        int expectedWords = 0;
        int expectedStates = 0;
        foreach (ref readonly var sectionValue in summaries)
        {
            expectedValues = checked(
                expectedValues + SectionValueCount(sectionValue));
            expectedWords = checked(
                expectedWords + SectionWordCount(sectionValue));
            expectedStates = checked(
                expectedStates + SectionStateWordCount(sectionValue));
        }

        if (values.Length != expectedValues)
        {
            throw new ArgumentException(
                "The value backing range does not match the classified layouts.",
                nameof(values));
        }

        if (words.Length != expectedWords)
        {
            throw new ArgumentException(
                "The word backing range does not match the classified layouts.",
                nameof(words));
        }

        if (states.Length != expectedStates)
        {
            throw new ArgumentException(
                "The state backing range does not match the classified layouts.",
                nameof(states));
        }
    }

    private static SectionPrerenderDescriptor CreateSectionLayout(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex,
        SectionSummary summary,
        ref int valueCursor,
        ref int wordCursor,
        ref int stateCursor) =>
        CreateSectionLayout(
            GatherSectionRows(cells, sectionIndex),
            sectionIndex,
            summary,
            ref valueCursor,
            ref wordCursor,
            ref stateCursor);

    private static SectionPrerenderDescriptor CreateSectionLayout(
        ReadOnlySpan<ushort> sectionRows,
        int sectionIndex,
        SectionSummary summary,
        ref int valueCursor,
        ref int wordCursor,
        ref int stateCursor)
    {
        int valueLength = SectionValueCount(summary);
        int valueOffset = valueLength == 0 ? -1 : valueCursor;
        valueCursor = checked(valueCursor + valueLength);

        bool packed = summary.Kind is SectionRepresentationKind.Packed
            or SectionRepresentationKind.MultiPacked;
        int packedWordLength = packed
            ? PackedWordCount(summary.BitsPerIndex)
            : 0;
        int packedWordOffset = packedWordLength == 0 ? -1 : wordCursor;
        wordCursor = checked(wordCursor + packedWordLength);
        int tileLength = packed
            ? checked(summary.TransparentIds * BoundaryFaceCount)
            : 0;
        int tileOffset = tileLength == 0 ? -1 : wordCursor;
        wordCursor = checked(wordCursor + tileLength);

        int opaqueBitsOffset = summary.OpaqueCount > 0
            ? stateCursor
            : -1;
        stateCursor = checked(
            stateCursor
            + (summary.OpaqueCount > 0 ? OccupancyWordsPerSection : 0));
        int transparentBitsOffset = summary.TransparentCount > 0
            ? stateCursor
            : -1;
        stateCursor = checked(
            stateCursor
            + (summary.TransparentCount > 0
                ? OccupancyWordsPerSection
                : 0));
        int emptyBitsOffset = summary.EmptyCount > 0
            ? stateCursor
            : -1;
        stateCursor = checked(
            stateCursor
            + (summary.EmptyCount > 0 ? OccupancyWordsPerSection : 0));
        int opaqueFaceBitsOffset = summary.OpaqueCount > 0
            ? stateCursor
            : -1;
        stateCursor = checked(
            stateCursor
            + (summary.OpaqueCount > 0 ? BoundaryWordsPerSection : 0));
        int transparentFaceBitsOffset = summary.TransparentCount > 0
            ? stateCursor
            : -1;
        stateCursor = checked(
            stateCursor
            + (summary.TransparentCount > 0
                ? BoundaryWordsPerSection
                : 0));

        ComputeSectionBounds(
            sectionRows,
            out bool hasBounds,
            out byte minX,
            out byte minY,
            out byte minZ,
            out byte maxX,
            out byte maxY,
            out byte maxZ);
        int baseX = (sectionIndex % VoxelMath.SectionsPerAxis)
            * VoxelMath.SectionDimension;
        int baseY = ((sectionIndex / VoxelMath.SectionsPerAxis)
                % VoxelMath.SectionsPerAxis)
            * VoxelMath.SectionDimension;
        int baseZ = (sectionIndex
                / (VoxelMath.SectionsPerAxis * VoxelMath.SectionsPerAxis))
            * VoxelMath.SectionDimension;
        return new SectionPrerenderDescriptor(
            sectionIndex,
            summary.Kind,
            summary.UniformBlockId,
            summary.OpaqueCount,
            summary.TransparentCount,
            summary.EmptyCount,
            summary.BitsPerIndex,
            valueOffset,
            valueLength,
            packedWordOffset,
            packedWordLength,
            tileOffset,
            tileLength,
            opaqueBitsOffset,
            transparentBitsOffset,
            emptyBitsOffset,
            opaqueFaceBitsOffset,
            transparentFaceBitsOffset,
            hasBounds,
            minX,
            minY,
            minZ,
            maxX,
            maxY,
            maxZ,
            baseX,
            baseY,
            baseZ,
            ContentTag: 0);
    }

    private static void PopulateSectionValuesAndWords<
        TValueBuffer,
        TWordBuffer>(
        ReadOnlySpan<ushort> sectionRows,
        SectionSummary summary,
        SectionPrerenderDescriptor descriptor,
        ref TValueBuffer values,
        ref TWordBuffer words)
        where TValueBuffer : ISectionInitializationBuffer<ushort>, allows ref struct
        where TWordBuffer : ISectionInitializationBuffer<uint>, allows ref struct
    {
        if (summary.Kind is not (
            SectionRepresentationKind.Expanded
            or SectionRepresentationKind.Packed
            or SectionRepresentationKind.MultiPacked))
        {
            return;
        }

        // A per-thread buffer: a stack buffer this size would be zeroed on
        // every call.
        Span<ushort> localIds = (t_faceScratch ??= new FaceScratch()).SectionIds;
        CopySectionIdsInLocalOrder(sectionRows, localIds);
        if (summary.Kind == SectionRepresentationKind.Expanded)
        {
            foreach (ref ushort blockId in localIds)
            {
                values.Append(blockId);
            }

            return;
        }

        Span<int> paletteByType = stackalloc int[VoxelMath.BlockTypes.Length];
        BuildSectionPalette(
            sectionRows,
            ref values,
            descriptor.ValueOffset,
            descriptor.ValueLength,
            paletteByType);
        AppendPackedIndices(
            localIds,
            descriptor,
            paletteByType,
            ref words);

        int tileCursor = 0;
        for (int paletteIndex = 0;
            paletteIndex < descriptor.ValueLength;
            paletteIndex++)
        {
            ushort blockId = values.ReadInitialized(
                descriptor.ValueOffset + paletteIndex);
            if (!VoxelMath.TransparentById[blockId])
            {
                continue;
            }

            for (int face = 0; face < BoundaryFaceCount; face++)
            {
                words.Append(
                    checked(
                        (uint)(blockId * BoundaryFaceCount + face)));
                tileCursor++;
            }
        }

        if (tileCursor != descriptor.TransparentTileLength)
        {
            throw new InvalidDataException(
                "Transparent section tile materialization disagrees with the palette.");
        }
    }

    private static void AppendPackedIndices<TWordBuffer>(
        scoped ReadOnlySpan<ushort> localIds,
        SectionPrerenderDescriptor descriptor,
        scoped Span<int> paletteByType,
        ref TWordBuffer words)
        where TWordBuffer : ISectionInitializationBuffer<uint>, allows ref struct
    {
        ulong pending = 0;
        int pendingBits = 0;
        int wordCount = 0;
        foreach (ref readonly ushort blockId in localIds)
        {
            int paletteIndex = paletteByType[VoxelMath.TypeIndexById[blockId]];
            pending |= unchecked((ulong)(uint)paletteIndex) << pendingBits;
            pendingBits += descriptor.BitsPerIndex;
            // UGG override: UGG7001
            // Why: Packed values are stored in words of 32 bits.
            if (pendingBits < 32)
            {
                continue;
            }

            words.Append(unchecked((uint)pending));
            wordCount++;
            pending >>= 32;
            pendingBits -= 32;
        }

        if (pendingBits > 0)
        {
            words.Append(unchecked((uint)pending));
            wordCount++;
        }

        if (wordCount != descriptor.PackedWordLength)
        {
            throw new InvalidDataException(
                "Packed section materialization did not fill its word range.");
        }
    }

    private static void PopulateSectionStates(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex,
        SectionPrerenderDescriptor descriptor,
        Span<ulong> states)
    {
        PopulateSectionStateWords(
            cells,
            sectionIndex,
            descriptor,
            states,
            clearStates: true);
    }

    private static void PopulateSectionStateWords(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex,
        SectionPrerenderDescriptor descriptor,
        Span<ulong> states,
        bool clearStates) =>
        PopulateSectionStateWords(
            GatherSectionRows(cells, sectionIndex),
            descriptor,
            states,
            clearStates);

    private static void PopulateSectionStateWords(
        ReadOnlySpan<ushort> sectionRows,
        SectionPrerenderDescriptor descriptor,
        Span<ulong> states,
        bool clearStates)
    {
        int start = FirstStateOffset(descriptor);
        int length = SectionStateLength(descriptor);
        if (states.Length != length)
        {
            throw new ArgumentException(
                "The state output range does not match the section layout.",
                nameof(states));
        }

        if (clearStates)
        {
            states.Clear();
        }

        PopulateSectionStateBits(
            sectionRows,
            descriptor,
            start,
            states,
            [],
            []);
    }

    private static void PopulateSectionStateWordsAndMasks(
        ReadOnlySpan<ushort> sectionRows,
        SectionSummary summary,
        SectionPrerenderDescriptor descriptor,
        Span<ulong> states,
        Span<ulong> transparentMasks,
        bool clearStates,
        bool clearTransparentMasks)
    {
        int start = FirstStateOffset(descriptor);
        int length = SectionStateLength(descriptor);
        if (states.Length != length)
        {
            throw new ArgumentException(
                "The state output range does not match the section layout.",
                nameof(states));
        }

        if (transparentMasks.Length
            % VoxelMath.TransparentMaskWordsPerId != 0)
        {
            throw new ArgumentException(
                "The transparent-mask output range is not complete.",
                nameof(transparentMasks));
        }

        if (BitOperations.PopCount(summary.TransparentTypeMask)
                * VoxelMath.TransparentMaskWordsPerId
            != transparentMasks.Length)
        {
            throw new ArgumentException(
                "The transparent-mask range does not match its material types.",
                nameof(transparentMasks));
        }

        Span<int> transparentMaskSlots =
            stackalloc int[VoxelMath.BlockTypes.Length];
        transparentMaskSlots.Fill(-1);
        int nextMaskSlot = 0;
        for (int typeIndex = 0;
            typeIndex < VoxelMath.BlockTypes.Length;
            typeIndex++)
        {
            if ((summary.TransparentTypeMask
                    & (1UL << typeIndex)) != 0)
            {
                transparentMaskSlots[typeIndex] =
                    nextMaskSlot++;
            }
        }

        if (clearStates)
        {
            states.Clear();
        }

        if (clearTransparentMasks)
        {
            transparentMasks.Clear();
        }

        PopulateSectionStateBits(
            sectionRows,
            descriptor,
            start,
            states,
            transparentMasks,
            transparentMaskSlots);
    }

    // Builds one Z plane's 64-bit words (4 per range: 4 X columns of 16 Y
    // bits each) in locals and ORs each into its output word once. Each
    // 16-cell X row is classified with vector compares into 16-bit masks,
    // which SpreadRow places at their (X & 3) * 16 + Y bits.
    private static void PopulateSectionStateBits(
        ReadOnlySpan<ushort> sectionRows,
        SectionPrerenderDescriptor descriptor,
        int start,
        Span<ulong> states,
        Span<ulong> transparentMasks,
        ReadOnlySpan<int> transparentMaskSlots)
    {
        // UGG override: UGG7001
        // Why: A plane's cells packed into 64 bit words.
        const int WordsPerPlane =
            VoxelMath.SectionDimension * VoxelMath.SectionDimension / 64;
        const int Empty = 0;
        // UGG override: UGG7001
        // Why: Index of the transparent plane in this method's occupancy buffer and offset list, between empty at 0 and opaque at 2.
        const int Transparent = 1;
        // UGG override: UGG7001
        // Why: Index of the opaque plane in this method's occupancy buffer and offset list, after empty at 0 and transparent at 1.
        const int Opaque = 2;
        ReadOnlySpan<BlockTypeDescriptor> types = VoxelMath.BlockTypes;
        ReadOnlySpan<bool> transparentByType = TransparentByType;
        bool buildMasks = !transparentMaskSlots.IsEmpty;
        // UGG override: UGG7001
        // Why: One plane of bits for each of the three occupancy kinds: empty, transparent and opaque.
        Span<ulong> occupancy = stackalloc ulong[3 * WordsPerPlane];
        Span<ulong> planeMasks = stackalloc ulong[types.Length * WordsPerPlane];
        Span<int> occupancyOffsets =
        [
            descriptor.EmptyBitsOffset - start,
            descriptor.TransparentBitsOffset - start,
            descriptor.OpaqueBitsOffset - start
        ];
        int transparentFaces = descriptor.TransparentFaceBitsOffset - start;
        int opaqueFaces = descriptor.OpaqueFaceBitsOffset - start;
        for (int localZ = 0; localZ < VoxelMath.SectionDimension; localZ++)
        {
            occupancy.Clear();
            ulong planeTypes = 0;
            for (int localY = 0; localY < VoxelMath.SectionDimension; localY++)
            {
                ReadOnlySpan<ushort> rowIds = sectionRows.Slice(
                    (localZ * VoxelMath.SectionDimension + localY) * VoxelMath.SectionDimension,
                    VoxelMath.SectionDimension);
                Vector128<ushort> low = Vector128.Create<ushort>(rowIds);
                Vector128<ushort> high = Vector128.Create<ushort>(rowIds[Vector128<ushort>.Count..]);
                uint emptyBits = RowBits(low, high, VoxelMath.AirBlockId);
                uint transparentBits = 0;
                for (int typeIndex = 1; typeIndex < types.Length; typeIndex++)
                {
                    if (!transparentByType[typeIndex])
                    {
                        continue;
                    }

                    uint typeBits = RowBits(low, high, types[typeIndex].Id);
                    if (typeBits == 0)
                    {
                        continue;
                    }

                    transparentBits |= typeBits;
                    if (buildMasks)
                    {
                        ulong typeBit = 1UL << typeIndex;
                        if ((planeTypes & typeBit) == 0)
                        {
                            planeTypes |= typeBit;
                            planeMasks.Slice(typeIndex * WordsPerPlane, WordsPerPlane).Clear();
                        }

                        SpreadRow(
                            planeMasks.Slice(typeIndex * WordsPerPlane, WordsPerPlane),
                            typeBits,
                            localY);
                    }
                }

                // UGG override: UGG7001
                // Why: A row is sixteen cells, one bit each.
                uint opaqueBits = ~(emptyBits | transparentBits) & 0xFFFF;
                RequireStateRange(occupancyOffsets[Empty], emptyBits, occupancy: true);
                RequireStateRange(occupancyOffsets[Transparent], transparentBits, occupancy: true);
                RequireStateRange(occupancyOffsets[Opaque], opaqueBits, occupancy: true);
                SpreadRow(occupancy.Slice(Empty * WordsPerPlane, WordsPerPlane), emptyBits, localY);
                SpreadRow(occupancy.Slice(Transparent * WordsPerPlane, WordsPerPlane), transparentBits, localY);
                SpreadRow(occupancy.Slice(Opaque * WordsPerPlane, WordsPerPlane), opaqueBits, localY);
                RequireStateRange(transparentFaces, transparentBits, occupancy: false);
                RequireStateRange(opaqueFaces, opaqueBits, occupancy: false);
                SetRowBoundaryBits(states, transparentFaces, transparentBits, localY, localZ);
                SetRowBoundaryBits(states, opaqueFaces, opaqueBits, localY, localZ);
            }

            int planeWord = localZ * WordsPerPlane;
            for (int range = 0; range < occupancyOffsets.Length; range++)
            {
                ReadOnlySpan<ulong> words = occupancy.Slice(range * WordsPerPlane, WordsPerPlane);
                if ((words[0] | words[1] | words[2] | words[3]) == 0)
                {
                    continue;
                }

                Span<ulong> target = states.Slice(occupancyOffsets[range] + planeWord, WordsPerPlane);
                for (int index = 0; index < WordsPerPlane; index++)
                {
                    target[index] |= words[index];
                }
            }

            while (planeTypes != 0)
            {
                int typeIndex = BitOperations.TrailingZeroCount(planeTypes);
                planeTypes &= planeTypes - 1;
                int maskWord =
                    transparentMaskSlots[typeIndex] * VoxelMath.TransparentMaskWordsPerId
                    + planeWord;
                for (int index = 0; index < WordsPerPlane; index++)
                {
                    transparentMasks[maskWord + index] |=
                        planeMasks[typeIndex * WordsPerPlane + index];
                }
            }
        }
    }

    private static void VerifySectionValuesAndWords(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex,
        SectionSummary summary,
        SectionPrerenderDescriptor descriptor,
        ReadOnlySpan<ushort> values,
        ReadOnlySpan<uint> words)
    {
        if (summary.Kind == SectionRepresentationKind.Expanded)
        {
            ReadOnlySpan<ushort> dense = values.Slice(
                descriptor.ValueOffset,
                descriptor.ValueLength);
            for (int localIndex = 0;
                localIndex < VoxelMath.CellsPerSection;
                localIndex++)
            {
                if (dense[localIndex] != GetSectionBlockId(
                    cells,
                    sectionIndex,
                    localIndex))
                {
                    throw new InvalidDataException(
                        $"Expanded section {sectionIndex} value {localIndex} is not canonical.");
                }
            }

            return;
        }

        if (summary.Kind is not (
            SectionRepresentationKind.Packed
            or SectionRepresentationKind.MultiPacked))
        {
            return;
        }

        Span<ushort> expectedPalette =
            stackalloc ushort[VoxelMath.BlockTypes.Length];
        Span<int> paletteByType = stackalloc int[VoxelMath.BlockTypes.Length];
        expectedPalette = expectedPalette.Slice(0, descriptor.ValueLength);
        BuildSectionPalette(
            cells,
            sectionIndex,
            expectedPalette,
            paletteByType);
        ReadOnlySpan<ushort> actualPalette = values.Slice(
            descriptor.ValueOffset,
            descriptor.ValueLength);
        if (!actualPalette.SequenceEqual(expectedPalette))
        {
            throw new InvalidDataException(
                $"Section {sectionIndex} palette is not canonical.");
        }

        // UGG override: UGG7001
        // Why: At most three index bits for each of 4096 cells fill 384 words, the largest packed section.
        Span<uint> expectedPacked = stackalloc uint[384];
        expectedPacked = expectedPacked.Slice(
            0,
            descriptor.PackedWordLength);
        expectedPacked.Clear();
        for (int localIndex = 0;
            localIndex < VoxelMath.CellsPerSection;
            localIndex++)
        {
            ushort blockId = GetSectionBlockId(
                cells,
                sectionIndex,
                localIndex);
            WritePackedIndex(
                expectedPacked,
                localIndex,
                descriptor.BitsPerIndex,
                paletteByType[VoxelMath.TypeIndexById[blockId]]);
        }

        if (!words.Slice(
                descriptor.PackedWordOffset,
                descriptor.PackedWordLength)
            .SequenceEqual(expectedPacked))
        {
            throw new InvalidDataException(
                $"Section {sectionIndex} packed words are not canonical.");
        }

        ReadOnlySpan<uint> actualTiles =
            descriptor.TransparentTileLength == 0
                ? []
                : words.Slice(
                    descriptor.TransparentTileOffset,
                    descriptor.TransparentTileLength);
        int tileCursor = 0;
        foreach (ref readonly var paletteIndexValue in expectedPalette)
        {
            ushort blockId = paletteIndexValue;
            if (!VoxelMath.TransparentById[blockId])
            {
                continue;
            }

            for (int face = 0; face < BoundaryFaceCount; face++)
            {
                uint expected = checked(
                    (uint)(blockId * BoundaryFaceCount + face));
                if (actualTiles[tileCursor++] != expected)
                {
                    throw new InvalidDataException(
                        $"Section {sectionIndex} transparent tile value is not canonical.");
                }
            }
        }

        if (tileCursor != actualTiles.Length)
        {
            throw new InvalidDataException(
                $"Section {sectionIndex} transparent tile range has trailing values.");
        }
    }

    // Bit X set where a 16-cell row holds blockId.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint RowBits(Vector128<ushort> low, Vector128<ushort> high, int blockId)
    {
        Vector128<ushort> id = Vector128.Create((ushort)blockId);
        return Vector128.ExtractMostSignificantBits(Vector128.Equals(low, id))
            | (Vector128.ExtractMostSignificantBits(Vector128.Equals(high, id))
                << Vector128<ushort>.Count);
    }

    // A cell needing a range the layout omitted fails as SetWordBit and
    // SetBoundaryBits do.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RequireStateRange(int offset, uint rowBits, bool occupancy)
    {
        if (rowBits != 0 && offset < 0)
        {
            throw new InvalidDataException(
                occupancy
                    ? "Section state omitted a required occupancy range."
                    : "Section state omitted a required boundary range.");
        }
    }

    // SetBoundaryBits for every cell set in a row's 16-bit mask.
    private static void SetRowBoundaryBits(
        Span<ulong> states,
        int offset,
        uint rowBits,
        int localY,
        int localZ)
    {
        // UGG override: UGG3105
        // Why: An empty row sets no face bit.
        if (rowBits == 0)
        {
            return;
        }

        const int Last = VoxelMath.SectionDimension - 1;
        if ((rowBits & 1) != 0)
        {
            SetFaceBit(states, offset, 0, localZ * 16 + localY);
        }

        if ((rowBits & (1u << Last)) != 0)
        {
            SetFaceBit(states, offset, 1, localZ * 16 + localY);
        }

        if (localY == 0)
        {
            SpreadRow(states.Slice(offset + 2 * BoundaryWordsPerFace, BoundaryWordsPerFace), rowBits, localZ);
        }

        if (localY == Last)
        {
            SpreadRow(states.Slice(offset + 3 * BoundaryWordsPerFace, BoundaryWordsPerFace), rowBits, localZ);
        }

        if (localZ == 0)
        {
            SpreadRow(states.Slice(offset + 4 * BoundaryWordsPerFace, BoundaryWordsPerFace), rowBits, localY);
        }

        if (localZ == Last)
        {
            SpreadRow(states.Slice(offset + 5 * BoundaryWordsPerFace, BoundaryWordsPerFace), rowBits, localY);
        }
    }

    // ORs bit (X & 3) * 16 + shift into word X / 4 for each bit X of a
    // 16-bit row mask.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SpreadRow(Span<ulong> words, uint rowBits, int shift)
    {
        ReadOnlySpan<ulong> spread = NibbleSpread;
        words[0] |= spread[(int)(rowBits & 0xF)] << shift;
        words[1] |= spread[(int)((rowBits >> 4) & 0xF)] << shift;
        words[2] |= spread[(int)((rowBits >> 8) & 0xF)] << shift;
        words[3] |= spread[(int)((rowBits >> 12) & 0xF)] << shift;
    }

    // Bit i of the index moved to bit 16 * i.
    private static ReadOnlySpan<ulong> NibbleSpread =>
    [
        0x0000_0000_0000_0000, 0x0000_0000_0000_0001, 0x0000_0000_0001_0000, 0x0000_0000_0001_0001,
        0x0000_0001_0000_0000, 0x0000_0001_0000_0001, 0x0000_0001_0001_0000, 0x0000_0001_0001_0001,
        0x0001_0000_0000_0000, 0x0001_0000_0000_0001, 0x0001_0000_0001_0000, 0x0001_0000_0001_0001,
        0x0001_0001_0000_0000, 0x0001_0001_0000_0001, 0x0001_0001_0001_0000, 0x0001_0001_0001_0001
    ];

    private static void VerifySectionStates(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex,
        SectionPrerenderDescriptor descriptor,
        ReadOnlySpan<ulong> states,
        int sectionStateStart,
        int sectionStateLength)
    {
        // UGG override: UGG7001
        // Why: No section needs more than 240 state words: three occupancy sets of 64 words and two face sets of 24.
        Span<ulong> expected = stackalloc ulong[240];
        expected = expected.Slice(0, sectionStateLength);
        SectionPrerenderDescriptor relative = descriptor with
        {
            OpaqueBitsOffset = RelativeOffset(
                descriptor.OpaqueBitsOffset,
                sectionStateStart),
            TransparentBitsOffset = RelativeOffset(
                descriptor.TransparentBitsOffset,
                sectionStateStart),
            EmptyBitsOffset = RelativeOffset(
                descriptor.EmptyBitsOffset,
                sectionStateStart),
            OpaqueFaceBitsOffset = RelativeOffset(
                descriptor.OpaqueFaceBitsOffset,
                sectionStateStart),
            TransparentFaceBitsOffset = RelativeOffset(
                descriptor.TransparentFaceBitsOffset,
                sectionStateStart)
        };
        PopulateSectionStates(
            cells,
            sectionIndex,
            relative,
            expected);
        if (!states.Slice(sectionStateStart, sectionStateLength)
            .SequenceEqual(expected))
        {
            throw new InvalidDataException(
                $"Section {sectionIndex} occupancy or boundary state is not canonical.");
        }
    }

    private static void BuildSectionPalette(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex,
        Span<ushort> palette,
        Span<int> paletteByType)
    {
        SpanSectionInitializationBuffer<ushort> buffer = new(palette);
        BuildSectionPalette(
            GatherSectionRows(cells, sectionIndex),
            ref buffer,
            offset: 0,
            palette.Length,
            paletteByType);
    }

    private static void BuildSectionPalette<TValueBuffer>(
        ReadOnlySpan<ushort> sectionRows,
        ref TValueBuffer palette,
        int offset,
        int length,
        scoped Span<int> paletteByType)
        where TValueBuffer : ISectionInitializationBuffer<ushort>, allows ref struct
    {
        Span<byte> seen = stackalloc byte[VoxelMath.BlockTypes.Length];
        paletteByType.Fill(-1);

        // Which types occur does not depend on the visiting order.
        ReadOnlySpan<byte> typeIndexById = VoxelMath.TypeIndexById;
        foreach (ref readonly ushort blockId in sectionRows)
        {
            seen[typeIndexById[blockId]] = 1;
        }

        int cursor = 0;
        for (int typeIndex = 0;
            typeIndex < VoxelMath.BlockTypes.Length;
            typeIndex++)
        {
            if (seen[typeIndex] == 0)
            {
                continue;
            }

            if ((uint)cursor >= (uint)length)
            {
                throw new InvalidDataException(
                    "Section palette classification undercounted a block id.");
            }

            paletteByType[typeIndex] = cursor;
            palette.Append(
                checked(
                    (ushort)VoxelMath.BlockTypes[typeIndex].Id));
            cursor++;
        }

        if (cursor != length)
        {
            throw new InvalidDataException(
                "Section palette classification overcounted block ids.");
        }
    }

    private static void WritePackedIndex(
        Span<uint> words,
        int localIndex,
        int bitsPerIndex,
        int value)
    {
        int bitPosition = checked(localIndex * bitsPerIndex);
        int wordIndex = bitPosition >> 5;
        int bitOffset = bitPosition & 31;
        words[wordIndex] |= unchecked((uint)value) << bitOffset;
        int available = 32 - bitOffset;
        if (available < bitsPerIndex)
        {
            words[wordIndex + 1] |= unchecked((uint)value) >> available;
        }
    }

    private static ushort GetSectionBlockId(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex,
        int localIndex)
    {
        int localY = localIndex & (VoxelMath.SectionDimension - 1);
        int packed = localIndex >> 4;
        int localX = packed & (VoxelMath.SectionDimension - 1);
        int localZ = packed >> 4;
        int baseX = (sectionIndex % VoxelMath.SectionsPerAxis)
            * VoxelMath.SectionDimension;
        int baseY = ((sectionIndex / VoxelMath.SectionsPerAxis)
                % VoxelMath.SectionsPerAxis)
            * VoxelMath.SectionDimension;
        int baseZ = (sectionIndex
                / (VoxelMath.SectionsPerAxis * VoxelMath.SectionsPerAxis))
            * VoxelMath.SectionDimension;
        int cellIndex = ((baseZ + localZ) * VoxelMath.ChunkDimension
                + baseY + localY)
            * VoxelMath.ChunkDimension
            + baseX
            + localX;
        return cells[cellIndex].BlockId;
    }

    private static void ComputeSectionBounds(
        ReadOnlySpan<ushort> sectionRows,
        out bool hasBounds,
        out byte minX,
        out byte minY,
        out byte minZ,
        out byte maxX,
        out byte maxY,
        out byte maxZ)
    {
        hasBounds = false;
        minX = minY = minZ = byte.MaxValue;
        maxX = maxY = maxZ = 0;

        // Each row contributes its first and last occupied X; min and max do
        // not depend on the visiting order.
        const int Side = VoxelMath.SectionDimension;
        // UGG override: UGG7001
        // Why: A section is sixteen cells on each side, so the bounds search visits every Z layer of it.
        for (int localZ = 0; localZ < Side; localZ++)
        {
            // UGG override: UGG7001
            // Why: A section is sixteen cells on each side, so the bounds search visits every row of the layer.
            for (int localY = 0; localY < Side; localY++)
            {
                // UGG override: UGG7001
                // Why: The rows are stored with X fastest, so each slice of sixteen IDs is one row along X.
                ReadOnlySpan<ushort> row = sectionRows.Slice((localZ * Side + localY) * Side, Side);
                // UGG override: UGG7001
                // Why: A row is sixteen cells, one bit each.
                uint occupied = ~RowBits(
                    Vector128.Create<ushort>(row),
                    Vector128.Create<ushort>(row[Vector128<ushort>.Count..]),
                    VoxelMath.AirBlockId) & 0xFFFF;
                if (occupied == 0)
                {
                    continue;
                }

                hasBounds = true;
                minX = Math.Min(minX, (byte)BitOperations.TrailingZeroCount(occupied));
                minY = Math.Min(minY, (byte)localY);
                minZ = Math.Min(minZ, (byte)localZ);
                maxX = Math.Max(maxX, (byte)(31 - BitOperations.LeadingZeroCount(occupied)));
                maxY = Math.Max(maxY, (byte)localY);
                maxZ = Math.Max(maxZ, (byte)localZ);
            }
        }

        if (!hasBounds)
        {
            minX = minY = minZ = 0;
        }
    }

    // First cell of a section: its local (0, 0, 0).
    private static int SectionBaseCell(int sectionIndex) =>
        VoxelMath.CellIndex(
            (sectionIndex % VoxelMath.SectionsPerAxis)
                * VoxelMath.SectionDimension,
            ((sectionIndex / VoxelMath.SectionsPerAxis)
                    % VoxelMath.SectionsPerAxis)
                * VoxelMath.SectionDimension,
            (sectionIndex
                    / (VoxelMath.SectionsPerAxis * VoxelMath.SectionsPerAxis))
                * VoxelMath.SectionDimension);

    // A section's IDs row by row (X fastest) in the per-thread scratch: the
    // one strided pass over its cells that its layout, values and states read.
    private static ReadOnlySpan<ushort> GatherSectionRows(
        ReadOnlySpan<VoxelCell> cells,
        int sectionIndex)
    {
        Span<ushort> rows = (t_faceScratch ??= new FaceScratch()).SectionRows;
        int sectionBase = SectionBaseCell(sectionIndex);
        for (int localZ = 0; localZ < VoxelMath.SectionDimension; localZ++)
        {
            for (int localY = 0; localY < VoxelMath.SectionDimension; localY++)
            {
                ReadOnlySpan<VoxelCell> source = cells.Slice(
                    sectionBase + SectionRowOffset(localZ, localY),
                    VoxelMath.SectionDimension);
                Span<ushort> target = rows.Slice(
                    (localZ * VoxelMath.SectionDimension + localY) * VoxelMath.SectionDimension,
                    VoxelMath.SectionDimension);
                for (int localX = 0; localX < source.Length; localX++)
                {
                    target[localX] = source[localX].BlockId;
                }
            }
        }

        return rows;
    }

    // A section's IDs in its Y-fastest local order, from its rows.
    private static void CopySectionIdsInLocalOrder(
        ReadOnlySpan<ushort> sectionRows,
        Span<ushort> localIds)
    {
        const int Side = VoxelMath.SectionDimension;
        // UGG override: UGG7001
        // Why: A section is sixteen cells on each side, so every Z layer of it is copied.
        for (int localZ = 0; localZ < Side; localZ++)
        {
            // UGG override: UGG7001
            // Why: A Z layer holds sixteen by sixteen IDs in both orders, so the target is taken one layer at a time.
            Span<ushort> plane = localIds.Slice(localZ * Side * Side, Side * Side);
            // UGG override: UGG7001
            // Why: Every row of the layer is copied, and each ID moves to its place in the Y-fastest order.
            for (int localY = 0; localY < Side; localY++)
            {
                // UGG override: UGG7001
                // Why: The source rows are stored with X fastest, so each slice of sixteen IDs is one row along X.
                ReadOnlySpan<ushort> row = sectionRows.Slice((localZ * Side + localY) * Side, Side);
                for (int localX = 0; localX < row.Length; localX++)
                {
                    plane[localX * Side + localY] = row[localX];
                }
            }
        }
    }

    private static int SectionRowOffset(int localZ, int localY) =>
        (localZ * VoxelMath.ChunkDimension + localY) * VoxelMath.ChunkDimension;

    private static void SetFaceBit(
        Span<ulong> states,
        int offset,
        int face,
        int bitIndex)
    {
        int index = offset
            + face * BoundaryWordsPerFace
            + (bitIndex >> 6);
        states[index] |= 1UL << (bitIndex & 63);
    }

    private static SectionPrerenderDescriptor RebaseSectionLayout(
        SectionPrerenderDescriptor descriptor,
        int valueStart,
        int wordStart,
        int stateStart) =>
        descriptor with
        {
            ValueOffset = RelativeOffset(
                descriptor.ValueOffset,
                valueStart),
            PackedWordOffset = RelativeOffset(
                descriptor.PackedWordOffset,
                wordStart),
            TransparentTileOffset = RelativeOffset(
                descriptor.TransparentTileOffset,
                wordStart),
            OpaqueBitsOffset = RelativeOffset(
                descriptor.OpaqueBitsOffset,
                stateStart),
            TransparentBitsOffset = RelativeOffset(
                descriptor.TransparentBitsOffset,
                stateStart),
            EmptyBitsOffset = RelativeOffset(
                descriptor.EmptyBitsOffset,
                stateStart),
            OpaqueFaceBitsOffset = RelativeOffset(
                descriptor.OpaqueFaceBitsOffset,
                stateStart),
            TransparentFaceBitsOffset = RelativeOffset(
                descriptor.TransparentFaceBitsOffset,
                stateStart)
        };

    private static int RelativeOffset(int offset, int start) =>
        offset < 0 ? -1 : checked(offset - start);

    private static int FirstStateOffset(
        SectionPrerenderDescriptor descriptor)
    {
        int start = int.MaxValue;
        start = MinimumPresent(start, descriptor.OpaqueBitsOffset);
        start = MinimumPresent(start, descriptor.TransparentBitsOffset);
        start = MinimumPresent(start, descriptor.EmptyBitsOffset);
        start = MinimumPresent(start, descriptor.OpaqueFaceBitsOffset);
        start = MinimumPresent(start, descriptor.TransparentFaceBitsOffset);
        return start == int.MaxValue ? 0 : start;
    }

    private static int SectionStateLength(
        SectionPrerenderDescriptor descriptor)
    {
        int start = FirstStateOffset(descriptor);
        int end = start;
        end = MaximumRangeEnd(
            end,
            descriptor.OpaqueBitsOffset,
            OccupancyWordsPerSection);
        end = MaximumRangeEnd(
            end,
            descriptor.TransparentBitsOffset,
            OccupancyWordsPerSection);
        end = MaximumRangeEnd(
            end,
            descriptor.EmptyBitsOffset,
            OccupancyWordsPerSection);
        end = MaximumRangeEnd(
            end,
            descriptor.OpaqueFaceBitsOffset,
            BoundaryWordsPerSection);
        end = MaximumRangeEnd(
            end,
            descriptor.TransparentFaceBitsOffset,
            BoundaryWordsPerSection);
        return checked(end - start);
    }

    private static int MinimumPresent(int current, int value) =>
        value < 0 ? current : Math.Min(current, value);

    private static int MaximumRangeEnd(
        int current,
        int offset,
        int length) =>
        offset < 0 ? current : Math.Max(current, checked(offset + length));

    private static int ComputeSectionContentTag(
        SectionPrerenderDescriptor descriptor,
        ReadOnlySpan<ushort> values,
        ReadOnlySpan<uint> words,
        ReadOnlySpan<ulong> states)
    {
        uint hash = BeginSectionContentTag(descriptor);
        if (descriptor.ValueLength > 0)
        {
            foreach (ref readonly ushort value in values.Slice(
                descriptor.ValueOffset,
                descriptor.ValueLength))
            {
                hash = Mix(hash, value);
            }
        }

        if (descriptor.PackedWordLength > 0)
        {
            foreach (ref readonly uint value in words.Slice(
                descriptor.PackedWordOffset,
                descriptor.PackedWordLength))
            {
                hash = Mix(hash, value);
            }
        }

        if (descriptor.TransparentTileLength > 0)
        {
            foreach (ref readonly uint value in words.Slice(
                descriptor.TransparentTileOffset,
                descriptor.TransparentTileLength))
            {
                hash = Mix(hash, value);
            }
        }

        int stateLength = SectionStateLength(descriptor);
        if (stateLength > 0)
        {
            foreach (ref readonly ulong value in states.Slice(
                FirstStateOffset(descriptor),
                stateLength))
            {
                hash = Mix(hash, unchecked((uint)value));
                hash = Mix(hash, unchecked((uint)(value >> 32)));
            }
        }

        int result = unchecked((int)hash);
        return result == 0 ? 1 : result;
    }

    private static int ComputeSectionContentTag<
        TValueBuffer,
        TWordBuffer>(
        SectionPrerenderDescriptor descriptor,
        ref TValueBuffer values,
        ref TWordBuffer words,
        ReadOnlySpan<ulong> states)
        where TValueBuffer : ISectionInitializationBuffer<ushort>, allows ref struct
        where TWordBuffer : ISectionInitializationBuffer<uint>, allows ref struct
    {
        uint hash = BeginSectionContentTag(descriptor);
        hash = values.MixInitialized(
            hash,
            descriptor.ValueOffset,
            descriptor.ValueLength);
        hash = words.MixInitialized(
            hash,
            descriptor.PackedWordOffset,
            descriptor.PackedWordLength);
        hash = words.MixInitialized(
            hash,
            descriptor.TransparentTileOffset,
            descriptor.TransparentTileLength);
        int stateLength = SectionStateLength(descriptor);
        if (stateLength > 0)
        {
            hash = MixSectionContent(
                hash,
                states.Slice(
                    FirstStateOffset(descriptor),
                    stateLength));
        }

        int result = unchecked((int)hash);
        return result == 0 ? 1 : result;
    }

    /// <summary>Adds one typed section range to a content tag.</summary>
    public static uint MixSectionContent<T>(
        uint hash,
        ReadOnlySpan<T> values)
        where T : unmanaged
    {
        if (typeof(T) == typeof(ushort))
        {
            // UGG override: UGG4002
            // Why: The test above shows that T is ushort, so the cast only changes the static type and leaves the bits unchanged.
            foreach (ref readonly ushort value in MemoryMarshal.Cast<T, ushort>(values))
            {
                hash = Mix(hash, value);
            }

            return hash;
        }

        if (typeof(T) == typeof(uint))
        {
            // UGG override: UGG4002
            // Why: The test above shows that T is uint, so the cast only changes the static type and leaves the bits unchanged.
            foreach (ref readonly uint value in MemoryMarshal.Cast<T, uint>(values))
            {
                hash = Mix(hash, value);
            }

            return hash;
        }

        if (typeof(T) == typeof(ulong))
        {
            // UGG override: UGG4002
            // Why: The test above shows that T is ulong, so the cast only changes the static type and leaves the bits unchanged.
            foreach (ref readonly ulong value in MemoryMarshal.Cast<T, ulong>(values))
            {
                hash = Mix(hash, unchecked((uint)value));
                hash = Mix(hash, unchecked((uint)(value >> 32)));
            }

            return hash;
        }

        throw new NotSupportedException(
            "The section content tag supports ushort, uint, and ulong storage.");
    }

    private static uint BeginSectionContentTag(
        SectionPrerenderDescriptor descriptor)
    {
        uint hash = 2_166_136_261;
        hash = Mix(hash, descriptor.SectionIndex);
        hash = Mix(hash, (int)descriptor.Kind);
        hash = Mix(hash, descriptor.UniformBlockId);
        hash = Mix(hash, descriptor.OpaqueCount);
        hash = Mix(hash, descriptor.TransparentCount);
        hash = Mix(hash, descriptor.EmptyCount);
        hash = Mix(hash, descriptor.BitsPerIndex);
        hash = Mix(hash, descriptor.HasBounds ? 1 : 0);
        hash = Mix(hash, descriptor.MinX);
        hash = Mix(hash, descriptor.MinY);
        hash = Mix(hash, descriptor.MinZ);
        hash = Mix(hash, descriptor.MaxX);
        hash = Mix(hash, descriptor.MaxY);
        hash = Mix(hash, descriptor.MaxZ);
        hash = Mix(hash, descriptor.SectionBaseX);
        hash = Mix(hash, descriptor.SectionBaseY);
        return Mix(hash, descriptor.SectionBaseZ);
    }

    private static uint Mix(uint hash, int value) =>
        Mix(hash, unchecked((uint)value));

    private static uint Mix(uint hash, uint value)
    {
        hash ^= value;
        return unchecked(hash * 16_777_619);
    }

    private static void AddSectionDescriptor(
        CanonicalHashAccumulator hash,
        SectionPrerenderDescriptor descriptor)
    {
        hash.AddInt32(descriptor.SectionIndex);
        hash.AddInt32((int)descriptor.Kind);
        hash.AddUInt16(descriptor.UniformBlockId);
        hash.AddInt32(descriptor.OpaqueCount);
        hash.AddInt32(descriptor.TransparentCount);
        hash.AddInt32(descriptor.EmptyCount);
        hash.AddInt32(descriptor.BitsPerIndex);
        hash.AddInt32(descriptor.ValueOffset);
        hash.AddInt32(descriptor.ValueLength);
        hash.AddInt32(descriptor.PackedWordOffset);
        hash.AddInt32(descriptor.PackedWordLength);
        hash.AddInt32(descriptor.TransparentTileOffset);
        hash.AddInt32(descriptor.TransparentTileLength);
        hash.AddInt32(descriptor.OpaqueBitsOffset);
        hash.AddInt32(descriptor.TransparentBitsOffset);
        hash.AddInt32(descriptor.EmptyBitsOffset);
        hash.AddInt32(descriptor.OpaqueFaceBitsOffset);
        hash.AddInt32(descriptor.TransparentFaceBitsOffset);
        hash.AddInt32(descriptor.HasBounds ? 1 : 0);
        hash.AddInt32(descriptor.MinX);
        hash.AddInt32(descriptor.MinY);
        hash.AddInt32(descriptor.MinZ);
        hash.AddInt32(descriptor.MaxX);
        hash.AddInt32(descriptor.MaxY);
        hash.AddInt32(descriptor.MaxZ);
        hash.AddInt32(descriptor.SectionBaseX);
        hash.AddInt32(descriptor.SectionBaseY);
        hash.AddInt32(descriptor.SectionBaseZ);
        hash.AddInt32(descriptor.ContentTag);
    }

    private static void VerifyTypedStream(
        ReadOnlySpan<FaceRecord> records,
        ReadOnlySpan<Vertex> vertices,
        ReadOnlySpan<int> indices)
    {
        int vertexCursor = 0;
        int indexCursor = 0;
        foreach (ref readonly var recordIndexValue in records)
        {
            ref readonly FaceRecord record = ref recordIndexValue;
            for (int face = 0; face < VoxelMath.FacesPerCell; face++)
            {
                if ((record.Mask & (1 << face)) == 0)
                {
                    continue;
                }

                int vertexOffset = vertexCursor;
                for (int corner = 0; corner < VoxelMath.VerticesPerFace; corner++)
                {
                    Vertex expected = new(
                        VoxelMath.VertexValue(record.CellIndex, face, corner, 0, record.BlockId),
                        VoxelMath.VertexValue(record.CellIndex, face, corner, 1, record.BlockId),
                        VoxelMath.VertexValue(record.CellIndex, face, corner, 2, record.BlockId),
                        face,
                        corner,
                        record.BlockId);
                    if ((uint)vertexCursor >= (uint)vertices.Length || vertices[vertexCursor++] != expected)
                    {
                        throw new InvalidDataException($"Vertex {vertexCursor - 1} is not canonical.");
                    }
                }

                for (int index = 0; index < VoxelMath.IndicesPerFace; index++)
                {
                    int expected = VoxelMath.IndexValue(vertexOffset, index);
                    if ((uint)indexCursor >= (uint)indices.Length || indices[indexCursor++] != expected)
                    {
                        throw new InvalidDataException($"Index {indexCursor - 1} is not canonical.");
                    }
                }
            }
        }

        if (vertexCursor != vertices.Length || indexCursor != indices.Length)
        {
            throw new InvalidDataException(
                "Typed output contains trailing or missing canonical values.");
        }
    }

    private static void VerifyRetainedStream(
        int seed,
        ReadOnlySpan<FaceRecord> records,
        ReadOnlySpan<PayloadSlice> slices,
        GpuStageBuffers stages)
    {
        int vertexCursor = 0;
        int sliceCursor = 0;
        // UGG override: UGG7001
        // Why: One expected byte offset for each of the five stage sizes, advanced face by face during verification.
        Span<int> stageCursors = stackalloc int[5];
        foreach (ref readonly var recordIndexValue in records)
        {
            ref readonly FaceRecord record = ref recordIndexValue;
            for (int face = 0; face < VoxelMath.FacesPerCell; face++)
            {
                if ((record.Mask & (1 << face)) == 0)
                {
                    continue;
                }

                int stageClass = StageClassIndex(record.StageBytes);
                int stageOffset = stageCursors[stageClass];
                PayloadSlice expectedSlice = new(
                    stageOffset,
                    record.StageBytes,
                    record.Alignment,
                    record.StageMask,
                    record.BlockId,
                    record.CellIndex);
                if ((uint)sliceCursor >= (uint)slices.Length
                    || slices[sliceCursor] != expectedSlice)
                {
                    throw new InvalidDataException(
                        $"Payload descriptor {sliceCursor} does not match canonical ordering.");
                }

                Span<byte> upload = stages.GetStage(
                    record.StageBytes,
                    stageOffset);
                int encodedCursor = 0;
                int payloadSeed = unchecked(
                    seed
                    + record.CellIndex * 11
                    + record.BlockId * 37
                    + record.StageMask * 13);
                for (int slot = 0; slot < record.PayloadBytes; slot++)
                {
                    // UGG override: UGG7001
                    // Why: The stage mask has four enable bits, and each payload byte takes the bit at its position modulo four.
                    byte expected = (record.StageMask & (1 << (slot % 4))) != 0
                        ? (byte)(unchecked(payloadSeed + slot * 17) & 0xFF)
                        : (byte)0;
                    if (upload[encodedCursor++] != expected)
                    {
                        throw new InvalidDataException(
                            $"Payload byte {encodedCursor - 1} is not canonical.");
                    }
                }

                int vertexOffset = vertexCursor;
                for (int corner = 0; corner < VoxelMath.VerticesPerFace; corner++)
                {
                    Vertex expected = new(
                        VoxelMath.VertexValue(
                            record.CellIndex,
                            face,
                            corner,
                            0,
                            record.BlockId),
                        VoxelMath.VertexValue(
                            record.CellIndex,
                            face,
                            corner,
                            1,
                            record.BlockId),
                        VoxelMath.VertexValue(
                            record.CellIndex,
                            face,
                            corner,
                            2,
                            record.BlockId),
                        face,
                        corner,
                        record.BlockId);
                    VerifyEncodedVertex(upload, ref encodedCursor, expected);
                    vertexCursor++;
                }

                for (int index = 0; index < VoxelMath.IndicesPerFace; index++)
                {
                    int expected = VoxelMath.IndexValue(vertexOffset, index);
                    if (ReadInt32(upload, ref encodedCursor) != expected)
                    {
                        throw new InvalidDataException(
                            $"Encoded index for face {sliceCursor} is not canonical.");
                    }
                }

                AssertZero(
                    upload[encodedCursor..],
                    "face padding");
                stageCursors[stageClass] = checked(
                    stageOffset + record.StageBytes);
                sliceCursor++;
            }
        }

        if (sliceCursor != slices.Length
            || stageCursors[0] != stages.GetAllBytes(160).Length
            || stageCursors[1] != stages.GetAllBytes(168).Length
            || stageCursors[2] != stages.GetAllBytes(176).Length
            || stageCursors[3] != stages.GetAllBytes(192).Length
            || stageCursors[4] != stages.GetAllBytes(224).Length)
        {
            throw new InvalidDataException(
                "Retained output contains trailing or missing canonical values.");
        }
    }

    private static void VerifyScatterRetainedStream(
        int seed,
        ReadOnlySpan<FaceRecord> records,
        ReadOnlySpan<PayloadSlice> slices,
        ReadOnlySpan<byte> payloadPatterns)
    {
        int sliceCursor = 0;
        // UGG override: UGG7001
        // Why: One expected byte offset for each of the five stage sizes, advanced face by face during verification.
        Span<int> stageCursors = stackalloc int[5];
        foreach (ref readonly var recordIndexValue in records)
        {
            ref readonly FaceRecord record =
                ref recordIndexValue;
            int payloadSeed = unchecked(
                seed
                + record.CellIndex * 11
                + record.BlockId * 37
                + record.StageMask * 13);
            ReadOnlySpan<byte> payload =
                GetPayloadPattern(
                    payloadPatterns,
                    record.PayloadBytes,
                    payloadSeed,
                    record.StageMask);
            uint remainingFaces =
                unchecked((uint)record.Mask) & 0b11_1111u;
            while (remainingFaces != 0)
            {
                remainingFaces &= remainingFaces - 1;
                int stageClass = StageClassIndex(
                    record.StageBytes);
                int stageOffset = stageCursors[stageClass];
                PayloadSlice expectedSlice = new(
                    stageOffset,
                    record.StageBytes,
                    record.Alignment,
                    record.StageMask,
                    record.BlockId,
                    record.CellIndex);
                if ((uint)sliceCursor >= (uint)slices.Length
                    || slices[sliceCursor] != expectedSlice)
                {
                    throw new InvalidDataException(
                        $"Scatter descriptor {sliceCursor} is not canonical.");
                }

                for (int slot = 0;
                    slot < record.PayloadBytes;
                    slot++)
                {
                    // UGG override: UGG7001
                    // Why: The stage mask has four enable bits, and each payload byte takes the bit at its position modulo four.
                    byte expected =
                        (record.StageMask
                            & (1 << (slot % 4))) != 0
                        ? (byte)(
                            unchecked(
                                payloadSeed + slot * 17)
                            & 0xFF)
                        : (byte)0;
                    if (payload[slot] != expected)
                    {
                        throw new InvalidDataException(
                            "A scatter payload byte is not canonical.");
                    }
                }

                stageCursors[stageClass] = checked(
                    stageOffset + record.StageBytes);
                sliceCursor++;
            }
        }

        if (sliceCursor != slices.Length)
        {
            throw new InvalidDataException(
                "Scatter output has a missing or trailing value.");
        }
    }

    private static void VerifyEncodedVertex(
        ReadOnlySpan<byte> upload,
        ref int offset,
        Vertex expected)
    {
        if (ReadInt32(upload, ref offset) != expected.X
            || ReadInt32(upload, ref offset) != expected.Y
            || ReadInt32(upload, ref offset) != expected.Z
            || ReadInt32(upload, ref offset) != expected.Face
            || ReadInt32(upload, ref offset) != expected.Corner
            || ReadInt32(upload, ref offset) != expected.BlockId)
        {
            throw new InvalidDataException("The upload vertex encoding differs from the materialized vertex.");
        }
    }

    private static int ReadInt32(ReadOnlySpan<byte> source, ref int offset)
    {
        // UGG override: UGG4002
        // Why: The upload holds vertex and index values as little-endian 32-bit integers, which callers compare with the expected values.
        int value = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset, sizeof(int)));
        offset += sizeof(int);
        return value;
    }

    private static void AssertZero(ReadOnlySpan<byte> bytes, string region)
    {
        if (bytes.IndexOfAnyExcept((byte)0) >= 0)
        {
            throw new InvalidDataException($"The canonical {region} contains a non-zero byte.");
        }
    }

    private static void WriteInt32(
        Span<byte> destination,
        ref int offset,
        int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(
            destination[offset..],
            value);
        offset += sizeof(int);
    }

    private static int WritePayload(
        Span<byte> destination,
        int length,
        int seed,
        int stageMask)
    {
        int patternOffset = PayloadPatternOffset(
            seed,
            stageMask);
        PayloadPatterns.AsSpan(
            patternOffset,
            length).CopyTo(destination);
        return CountEnabledPayloadBytes(
            length,
            stageMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountEnabledPayloadBytes(
        int length,
        int stageMask)
    {
        int enabledBits = stageMask & 0b1111;
        int completeGroups = length >> 2;
        int remainderMask = enabledBits
            & ((1 << (length & 3)) - 1);
        return checked(
            completeGroups * EnabledByteCounts[enabledBits]
            + EnabledByteCounts[remainderMask]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> GetPayloadPattern(
        ReadOnlySpan<byte> payloadPatterns,
        int length,
        int seed,
        int stageMask) =>
        payloadPatterns.Slice(
            PayloadPatternOffset(seed, stageMask),
            length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteFaceVertices(
        FaceRecord record,
        int face,
        Span<Vertex> destination)
    {
        int x = record.CellIndex % VoxelMath.ChunkDimension;
        int yz = record.CellIndex / VoxelMath.ChunkDimension;
        int y = yz % VoxelMath.ChunkDimension;
        int z = yz / VoxelMath.ChunkDimension;
        WriteFaceVertices(x, y, z, record.BlockId, face, destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteFaceVertices(
        int x,
        int y,
        int z,
        int blockId,
        int face,
        Span<Vertex> destination)
    {
        switch (face)
        {
            case 0:
                destination[0] = new(x, y, z, face, 0, blockId);
                destination[1] = new(x, y, z + 1, face, 1, blockId);
                destination[2] = new(x, y + 1, z + 1, face, 2, blockId);
                destination[3] = new(x, y + 1, z, face, 3, blockId);
                return;
            // UGG override: UGG7001
            // Why: Face 1 is the +X side of the cell, so its four vertices use x plus one.
            case 1:
                destination[0] = new(x + 1, y, z, face, 0, blockId);
                destination[1] = new(x + 1, y, z + 1, face, 1, blockId);
                destination[2] = new(x + 1, y + 1, z + 1, face, 2, blockId);
                destination[3] = new(x + 1, y + 1, z, face, 3, blockId);
                return;
            // UGG override: UGG7001
            // Why: Face 2 is the -Y side of the cell, so its four vertices keep y.
            case 2:
                destination[0] = new(x, y, z, face, 0, blockId);
                destination[1] = new(x + 1, y, z + 1, face, 1, blockId);
                destination[2] = new(x, y, z + 1, face, 2, blockId);
                destination[3] = new(x + 1, y, z, face, 3, blockId);
                return;
            // UGG override: UGG7001
            // Why: Face 3 is the +Y side of the cell, so its four vertices use y plus one.
            case 3:
                destination[0] = new(x, y + 1, z, face, 0, blockId);
                destination[1] = new(x + 1, y + 1, z + 1, face, 1, blockId);
                destination[2] = new(x, y + 1, z + 1, face, 2, blockId);
                destination[3] = new(x + 1, y + 1, z, face, 3, blockId);
                return;
            // UGG override: UGG7001
            // Why: Face 4 is the -Z side of the cell, so its four vertices keep z.
            case 4:
                destination[0] = new(x, y, z, face, 0, blockId);
                destination[1] = new(x + 1, y, z, face, 1, blockId);
                destination[2] = new(x, y + 1, z, face, 2, blockId);
                destination[3] = new(x + 1, y + 1, z, face, 3, blockId);
                return;
            // UGG override: UGG7001
            // Why: Face 5 is the +Z side of the cell, so its four vertices use z plus one.
            case 5:
                destination[0] = new(x, y, z + 1, face, 0, blockId);
                destination[1] = new(x + 1, y, z + 1, face, 1, blockId);
                destination[2] = new(x, y + 1, z + 1, face, 2, blockId);
                destination[3] = new(x + 1, y + 1, z + 1, face, 3, blockId);
                return;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(face));
        }
    }

    // UGG override: UGG7001
    // Why: A vertex is six integers: x, y, z, face, corner and block ID.
    private const int VertexInts = 6;

    // A face's four vertices at (0, 0, 0) with block 0, from the scalar writer;
    // the vector writer adds the cell's (x, y, z, 0, 0, blockId) to them.
    private static readonly int[] FaceVertexTemplates = CreateFaceVertexTemplates();

    private static int[] CreateFaceVertexTemplates()
    {
        Vertex[] vertices =
            new Vertex[VoxelMath.FacesPerCell * VoxelMath.VerticesPerFace];
        for (int face = 0; face < VoxelMath.FacesPerCell; face++)
        {
            WriteFaceVertices(
                0,
                0,
                0,
                0,
                face,
                vertices.AsSpan(
                    face * VoxelMath.VerticesPerFace,
                    VoxelMath.VerticesPerFace));
        }

        // UGG override: UGG4002
        // Why: The templates are kept as integers so that the vector writer can add each cell's offsets to them.
        return MemoryMarshal.Cast<Vertex, int>(vertices).ToArray();
    }

    // A face's 24 vertex ints repeat (x, y, z, 0, 0, blockId) every six, so
    // as 4-int vectors they cycle through three base vectors.
    [StructLayout(LayoutKind.Auto)]
    private readonly struct FaceVertexOrigin
    {
        internal readonly Vector128<int> First;
        internal readonly Vector128<int> Second;
        internal readonly Vector128<int> Third;

        internal FaceVertexOrigin(int cellIndex, int blockId)
        {
            int x = cellIndex % VoxelMath.ChunkDimension;
            int yz = cellIndex / VoxelMath.ChunkDimension;
            int y = yz % VoxelMath.ChunkDimension;
            int z = yz / VoxelMath.ChunkDimension;
            First = Vector128.Create(x, y, z, 0);
            Second = Vector128.Create(0, blockId, x, y);
            Third = Vector128.Create(z, 0, 0, blockId);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteFaceVertices(
        int face,
        in FaceVertexOrigin origin,
        Span<int> destination)
    {
        const int Lanes = 4;
        ReadOnlySpan<int> template = FaceVertexTemplates.AsSpan(
            face * VoxelMath.VerticesPerFace * VertexInts,
            VoxelMath.VerticesPerFace * VertexInts);
        (Vector128.Create(template) + origin.First).CopyTo(destination);
        (Vector128.Create(template[(1 * Lanes)..]) + origin.Second).CopyTo(destination[(1 * Lanes)..]);
        (Vector128.Create(template[(2 * Lanes)..]) + origin.Third).CopyTo(destination[(2 * Lanes)..]);
        (Vector128.Create(template[(3 * Lanes)..]) + origin.First).CopyTo(destination[(3 * Lanes)..]);
        (Vector128.Create(template[(4 * Lanes)..]) + origin.Second).CopyTo(destination[(4 * Lanes)..]);
        (Vector128.Create(template[(5 * Lanes)..]) + origin.Third).CopyTo(destination[(5 * Lanes)..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteFaceIndices(
        int vertexOffset,
        Span<int> destination)
    {
        // (v, v + 1, v + 2, v + 2) as one vector, then v + 3 and v.
        (Vector128.Create(vertexOffset) + Vector128.Create(0, 1, 2, 2)).CopyTo(destination);
        destination[4] = vertexOffset + 3;
        destination[5] = vertexOffset;
    }

    private static void WriteVertices(
        ReadOnlySpan<Vertex> values,
        Span<byte> destination,
        ref int offset)
    {
        if (BitConverter.IsLittleEndian)
        {
            ReadOnlySpan<byte> bytes =
                MemoryMarshal.AsBytes(values);
            bytes.CopyTo(destination[offset..]);
            offset += bytes.Length;
            return;
        }

        foreach (ref readonly Vertex value in values)
        {
            WriteInt32(destination, ref offset, value.X);
            WriteInt32(destination, ref offset, value.Y);
            WriteInt32(destination, ref offset, value.Z);
            WriteInt32(destination, ref offset, value.Face);
            WriteInt32(destination, ref offset, value.Corner);
            WriteInt32(destination, ref offset, value.BlockId);
        }
    }

    private static void WriteInt32Values(
        ReadOnlySpan<int> values,
        Span<byte> destination,
        ref int offset)
    {
        if (BitConverter.IsLittleEndian)
        {
            ReadOnlySpan<byte> bytes =
                MemoryMarshal.AsBytes(values);
            bytes.CopyTo(destination[offset..]);
            offset += bytes.Length;
            return;
        }

        foreach (ref readonly int value in values)
        {
            WriteInt32(destination, ref offset, value);
        }
    }

    private static int CalculateMaximumPressureStageBytesPerFace()
    {
        int maximum = 0;
        foreach (BlockTypeDescriptor type in VoxelMath.BlockTypes)
        {
            maximum = Math.Max(
                maximum,
                PressureStageBytes(type));
        }

        return maximum;
    }

    private static int CalculateMaximumPayloadBytes()
    {
        int maximum = 0;
        foreach (BlockTypeDescriptor type in VoxelMath.BlockTypes)
        {
            maximum = Math.Max(
                maximum,
                type.PayloadBytes);
        }

        return maximum;
    }

    private static byte[] CreatePayloadPatterns()
    {
        byte[] patterns = GC.AllocateUninitializedArray<byte>(
            checked(16 * 256 * MaximumPayloadBytes));
        for (int enabledBits = 0;
            // UGG override: UGG7001
            // Why: Four stage mask bits give sixteen combinations, and payload patterns are built for each of them.
            enabledBits < 16;
            enabledBits++)
        {
            for (int seed = 0;
                seed <= byte.MaxValue;
                seed++)
            {
                int patternOffset = checked(
                    ((enabledBits << 8) + seed)
                    * MaximumPayloadBytes);
                Span<byte> pattern = patterns.AsSpan(
                    patternOffset,
                    MaximumPayloadBytes);
                for (int offset = 0;
                    offset < pattern.Length;
                    offset++)
                {
                    pattern[offset] =
                        (enabledBits & (1 << (offset & 3))) == 0
                            ? (byte)0
                            : (byte)unchecked(seed + offset * 17);
                }
            }
        }

        return patterns;
    }

    private static int PressureStageBytes(BlockTypeDescriptor type)
    {
        return VoxelMath.AlignUp(
            checked(
                type.PayloadBytes
                + VoxelMath.VerticesPerFace * VoxelMath.VertexBytes
                + VoxelMath.IndicesPerFace * VoxelMath.IndexBytes
                + GpuCommandPaddingBytesPerFace),
            type.Alignment);
    }

    private ref struct SpanSectionInitializationBuffer<T>
        : ISectionInitializationBuffer<T>
        where T : unmanaged
    {
        private readonly Span<T> _values;
        private int _position;

        internal SpanSectionInitializationBuffer(Span<T> values)
        {
            _values = values;
            _position = 0;
        }

        public int Length => _values.Length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Append(T value)
        {
            _values[_position++] = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T ReadInitialized(int index) => _values[index];

        public void Complete()
        {
            if (_position != _values.Length)
            {
                throw new InvalidOperationException(
                    "The section initializer did not write its complete range.");
            }
        }

        public uint MixInitialized(
            uint hash,
            int start,
            int length)
        {
            if (length == 0)
            {
                return hash;
            }

            return MixSectionContent<T>(
                hash,
                _values.Slice(start, length));
        }
    }

    private ref struct SpanOutputInitializationBuffer<T>
        : IOutputInitializationBuffer<T>
    {
        private readonly Span<T> _values;

        internal SpanOutputInitializationBuffer(Span<T> values)
        {
            _values = values;
        }

        public int Length => _values.Length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(int index, T value)
        {
            _values[index] = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(int start, scoped ReadOnlySpan<T> source)
        {
            source.CopyTo(_values[start..]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Fill(int start, int length, T value)
        {
            _values.Slice(start, length).Fill(value);
        }
    }
}
