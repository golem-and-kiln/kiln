using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using DecompObserver.Models;

namespace DecompObserver.Services;

public sealed record CodeSizeEstimate(
    long EstimatedCodeBytes,
    long RawCodeSectionBytes,
    string SourceLabel,
    long EstimatedSdkBytes = 0,
    int EstimatedFunctionCount = 0,
    IReadOnlyList<string>? DetectedMiddleware = null);

public static class BinaryCodeEstimatorService
{
    public const int EstimatorVersion = 3;

    internal sealed record IsoFileEntry(string RelativePath, uint Lba, long SizeBytes);

    private sealed class Iso9660Reader : IDisposable
    {
        private readonly FileStream _fs;

        private readonly int _sectorStride;

        private readonly int _userOffset;

        private readonly List<IsoFileEntry> _entries = new List<IsoFileEntry>();

        public IReadOnlyList<IsoFileEntry> Entries => _entries;

        private Iso9660Reader(FileStream fs, int sectorStride, int userOffset, byte[] pvd)
        {
            _fs = fs;
            _sectorStride = sectorStride;
            _userOffset = userOffset;
            uint dirLba = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(158, 4));
            uint dirSize = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(166, 4));
            WalkDirectory(dirLba, dirSize, "", 0);
        }

        public static Iso9660Reader? TryOpen(string path)
        {
            FileStream fileStream = null;
            try
            {
                fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] array = new byte[2048];
                (int, int)[] array2 = new(int, int)[4]
                {
                    (2048, 0),
                    (2352, 16),
                    (2352, 24),
                    (2352, 0)
                };
                for (int i = 0; i < array2.Length; i++)
                {
                    (int, int) tuple = array2[i];
                    int item = tuple.Item1;
                    int item2 = tuple.Item2;
                    long num = 16L * (long)item + item2;
                    if (num + 2048 <= fileStream.Length)
                    {
                        fileStream.Seek(num, SeekOrigin.Begin);
                        if (ReadExact(fileStream, array) && array[0] == 1 && array[1] == 67 && array[2] == 68 && array[3] == 48 && array[4] == 48 && array[5] == 49 && array[6] == 1)
                        {
                            return new Iso9660Reader(fileStream, item, item2, array);
                        }
                    }
                }
                fileStream.Dispose();
                return null;
            }
            catch
            {
                fileStream?.Dispose();
                return null;
            }
        }

        public IsoFileEntry? FindFile(string relPath)
        {
            return FindEntry(_entries, relPath);
        }

        public byte[] ReadFileBytes(IsoFileEntry entry, long maxBytes)
        {
            int num = (int)Math.Min(entry.SizeBytes, maxBytes);
            if (num <= 0)
            {
                return Array.Empty<byte>();
            }
            byte[] array = new byte[num];
            int num2 = 0;
            uint num3 = entry.Lba;
            byte[] array2 = new byte[2048];
            while (num2 < num && ReadSector(num3, array2))
            {
                int num4 = Math.Min(2048, num - num2);
                Buffer.BlockCopy(array2, 0, array, num2, num4);
                num2 += num4;
                num3++;
            }
            if (num2 != num)
            {
                return array[..num2];
            }
            return array;
        }

        private bool ReadSector(uint lba, byte[] out2048)
        {
            long num = lba * _sectorStride + _userOffset;
            if (num < 0 || num + 2048 > _fs.Length)
            {
                return false;
            }
            _fs.Seek(num, SeekOrigin.Begin);
            return ReadExact(_fs, out2048);
        }

        private void WalkDirectory(uint dirLba, uint dirSize, string prefix, int depth)
        {
            if (depth > 5 || dirSize == 0 || dirSize > 2097152)
            {
                return;
            }
            uint num = (dirSize + 2047) / 2048;
            byte[] array = new byte[num * 2048];
            byte[] array2 = new byte[2048];
            for (uint num2 = 0u; num2 < num; num2++)
            {
                if (!ReadSector(dirLba + num2, array2))
                {
                    return;
                }
                Buffer.BlockCopy(array2, 0, array, (int)(num2 * 2048), 2048);
            }
            int num3 = 0;
            while (num3 < dirSize)
            {
                byte b = array[num3];
                if (b == 0)
                {
                    int num4 = (num3 / 2048 + 1) * 2048;
                    if (num4 < dirSize)
                    {
                        num3 = num4;
                        continue;
                    }
                    break;
                }
                if (num3 + b > dirSize || b < 34)
                {
                    break;
                }
                uint num5 = BinaryPrimitives.ReadUInt32LittleEndian(array.AsSpan(num3 + 2, 4));
                uint num6 = BinaryPrimitives.ReadUInt32LittleEndian(array.AsSpan(num3 + 10, 4));
                byte b2 = array[num3 + 25];
                byte b3 = array[num3 + 32];
                if (num3 + 33 + b3 <= dirSize && b3 > 0)
                {
                    byte b4 = array[num3 + 33];
                    if (b3 != 1 || (b4 != 0 && b4 != 1))
                    {
                        string text = Encoding.ASCII.GetString(array, num3 + 33, b3);
                        int num7 = text.IndexOf(';');
                        if (num7 >= 0)
                        {
                            text = text.Substring(0, num7);
                        }
                        string text2 = (string.IsNullOrEmpty(prefix) ? text : (prefix + "/" + text));
                        if ((b2 & 2) != 0)
                        {
                            WalkDirectory(num5, num6, text2, depth + 1);
                        }
                        else
                        {
                            _entries.Add(new IsoFileEntry(text2, num5, num6));
                        }
                    }
                }
                num3 += b;
            }
        }

        public void Dispose()
        {
            _fs.Dispose();
        }
    }

    private const long MaxElfReadBytes = 33554432L;

    private const long MaxPeScanBytes = 67108864L;

    private const long MaxN64ScanBytes = 67108864L;

    private const int MipsBlockBytes = 4096;

    private static readonly string[] PcRedistDllPrefixes = new string[22]
    {
        "msvcr", "msvcp", "vcruntime", "d3dx", "d3dcompiler", "xinput", "xaudio", "binkw", "fmod", "mss32",
        "physx", "ogg", "vorbis", "zlib", "openal", "sdl", "steam_api", "dxvk", "nvapi", "amd_",
        "api-ms-", "ucrtbase"
    };

    private static readonly byte[][] StaticCrtMarkers = new byte[5][]
    {
        Encoding.ASCII.GetBytes("Microsoft Visual C++ Runtime Library"),
        Encoding.ASCII.GetBytes("__tmainCRTStartup"),
        Encoding.ASCII.GetBytes("R6002"),
        Encoding.ASCII.GetBytes("mingw_init"),
        Encoding.ASCII.GetBytes("__mingw_")
    };

    private sealed record MiddlewareSpec(string Label, long EstimatedBytes, byte[][] Markers);

    private static readonly MiddlewareSpec[] PcMiddlewareSpecs =
    [
        new("Vorbis", 95_000L, [Encoding.ASCII.GetBytes("Xiph.Org libVorbis")]),
        new("libpng", 85_000L, [Encoding.ASCII.GetBytes("libpng version")]),
        new("zlib", 65_000L, [Encoding.ASCII.GetBytes("deflate 1."), Encoding.ASCII.GetBytes("inflate 1.")]),
        new("OpenSSL", 220_000L, [Encoding.ASCII.GetBytes("OpenSSL")]),
        new("Acknex", 260_000L, [Encoding.ASCII.GetBytes("Conitec"), Encoding.ASCII.GetBytes("acknex")]),
        new("D3DX", 180_000L, [Encoding.ASCII.GetBytes("D3DX")]),
        new("Lua", 110_000L, [Encoding.ASCII.GetBytes("Lua 4."), Encoding.ASCII.GetBytes("Lua 5."), Encoding.ASCII.GetBytes("lua_pcall")]),
        new("FreeType", 120_000L, [Encoding.ASCII.GetBytes("FreeType")]),
        new("libjpeg", 90_000L, [Encoding.ASCII.GetBytes("JPEG parameter struct")]),
        new("Miles Sound", 110_000L, [Encoding.ASCII.GetBytes("Miles Sound")]),
        new("FMOD", 160_000L, [Encoding.ASCII.GetBytes("FMOD")]),
        new("Bink", 140_000L, [Encoding.ASCII.GetBytes("Bink"), Encoding.ASCII.GetBytes("RAD Video")]),
        new("RenderWare", 360_000L, [Encoding.ASCII.GetBytes("RwEngine"), Encoding.ASCII.GetBytes("RpWorld")]),
        new("Havok", 420_000L, [Encoding.ASCII.GetBytes("hkWorld"), Encoding.ASCII.GetBytes("hkpWorld"), Encoding.ASCII.GetBytes("Havok")]),
        new("Bullet/ODE", 180_000L, [Encoding.ASCII.GetBytes("btDiscreteDynamicsWorld"), Encoding.ASCII.GetBytes("dWorldStep")])
    ];

    private static readonly MiddlewareSpec[] ConsoleMiddlewareSpecs =
    [
        new("RenderWare", 420_000L, [Encoding.ASCII.GetBytes("RwEngine"), Encoding.ASCII.GetBytes("RpWorld"), Encoding.ASCII.GetBytes("RpClump"), Encoding.ASCII.GetBytes("RwStream")]),
        new("Havok", 480_000L, [Encoding.ASCII.GetBytes("hkWorld"), Encoding.ASCII.GetBytes("hkpWorld"), Encoding.ASCII.GetBytes("Havok")]),
        new("CRI ADX", 180_000L, [Encoding.ASCII.GetBytes("adxm_"), Encoding.ASCII.GetBytes("adxt_"), Encoding.ASCII.GetBytes("CRI ADX")]),
        new("Lua", 110_000L, [Encoding.ASCII.GetBytes("Lua 4."), Encoding.ASCII.GetBytes("Lua 5."), Encoding.ASCII.GetBytes("lua_pcall")]),
        new("Bink", 140_000L, [Encoding.ASCII.GetBytes("Bink"), Encoding.ASCII.GetBytes("RAD Video")]),
        new("Miles/SCREAM", 90_000L, [Encoding.ASCII.GetBytes("Miles Sound"), Encoding.ASCII.GetBytes("scream.irx")]),
        new("FMOD", 160_000L, [Encoding.ASCII.GetBytes("FMOD")]),
        new("PhysX/NovodeX", 350_000L, [Encoding.ASCII.GetBytes("NovodeX"), Encoding.ASCII.GetBytes("PhysX")])
    ];

    private static readonly Regex Boot2Regex = new Regex("BOOT2\\s*=\\s*cdrom0?:[\\\\\\/]*([^\\s;\\r\\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Boot1Regex = new Regex("BOOT\\s*=\\s*cdrom0?:[\\\\\\/]*([^\\s;\\r\\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CueFileRegex = new Regex("^\\s*FILE\\s+(?:\"([^\"]+)\"|(\\S+))", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    public static CodeSizeEstimate? EstimateForRom(string platformId, string romFilePath, IReadOnlyList<string>? companionFiles = null, string? chdPeekExePath = null)
    {
        if (string.IsNullOrWhiteSpace(romFilePath) || !File.Exists(romFilePath))
        {
            return null;
        }
        string text = platformId.Trim().ToLowerInvariant();
        try
        {
            return text switch
            {
                "pc" => EstimatePcForRom(romFilePath, companionFiles), 
                "ps2" => EstimatePs2Rom(romFilePath, chdPeekExePath), 
                "ps1" => EstimatePs1Rom(romFilePath, companionFiles, chdPeekExePath), 
                "n64" => EstimateN64Rom(romFilePath), 
                _ => null, 
            };
        }
        catch
        {
            return null;
        }
    }

    private static CodeSizeEstimate? EstimatePcForRom(string mainExePath, IReadOnlyList<string>? companionFiles)
    {
        List<string> list = new List<string> { mainExePath };
        if (companionFiles != null)
        {
            list.AddRange(companionFiles);
        }
        return EstimatePcBinaries(Path.GetDirectoryName(mainExePath) ?? "", list);
    }

    public static CodeSizeEstimate? EstimatePcBinaries(string baseDir, IReadOnlyList<string> relativeOrFullPaths)
    {
        if (relativeOrFullPaths.Count == 0)
        {
            return null;
        }
        HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long num = 0L;
        long num2 = 0L;
        long totalSdk = 0L;
        int totalFuncs = 0;
        var middleware = new List<string>();
        var middlewareSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relativeOrFullPath in relativeOrFullPaths)
        {
            if (string.IsNullOrWhiteSpace(relativeOrFullPath))
            {
                continue;
            }
            string text = relativeOrFullPath.Trim().Replace('/', Path.DirectorySeparatorChar);
            string text2 = (Path.IsPathRooted(text) ? Path.GetFullPath(text) : ((!string.IsNullOrWhiteSpace(baseDir)) ? Path.GetFullPath(Path.Combine(baseDir, text)) : ""));
            if (string.IsNullOrWhiteSpace(text2) || !File.Exists(text2) || !hashSet.Add(text2))
            {
                continue;
            }
            string fileName = Path.GetFileName(text2);
            if (!fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !IsRedistributableDll(fileName))
            {
                CodeSizeEstimate? codeSizeEstimate = EstimateSinglePeFile(text2);
                if (codeSizeEstimate is not null)
                {
                    num += codeSizeEstimate.RawCodeSectionBytes;
                    num2 += codeSizeEstimate.EstimatedCodeBytes;
                    totalSdk += codeSizeEstimate.EstimatedSdkBytes;
                    totalFuncs += codeSizeEstimate.EstimatedFunctionCount;
                    if (codeSizeEstimate.DetectedMiddleware is not null)
                    {
                        foreach (string tag in codeSizeEstimate.DetectedMiddleware)
                        {
                            if (middlewareSeen.Add(tag))
                            {
                                middleware.Add(tag);
                            }
                        }
                    }
                }
            }
        }
        if (num <= 0 || num2 <= 0)
        {
            return null;
        }
        return new CodeSizeEstimate(num2, num, "PE .text (est. non-SDK)", totalSdk, totalFuncs, middleware);
    }

    private static bool IsRedistributableDll(string fileName)
    {
        string[] pcRedistDllPrefixes = PcRedistDllPrefixes;
        foreach (string value in pcRedistDllPrefixes)
        {
            if (fileName.StartsWith(value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static CodeSizeEstimate? EstimateSinglePeFile(string filePath)
    {
        try
        {
            using FileStream fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fileStream.Length < 256)
            {
                return null;
            }
            Span<byte> buffer = stackalloc byte[64];
            if (!ReadExact(fileStream, buffer) || buffer[0] != 77 || buffer[1] != 90)
            {
                return null;
            }
            ref Span<byte> reference = ref buffer;
            int num = BinaryPrimitives.ReadInt32LittleEndian(reference.Slice(60, reference.Length - 60));
            if (num < 64 || (long)num + 24L > fileStream.Length)
            {
                return null;
            }
            fileStream.Seek(num, SeekOrigin.Begin);
            Span<byte> buffer2 = stackalloc byte[24];
            if (!ReadExact(fileStream, buffer2) || buffer2[0] != 80 || buffer2[1] != 69 || buffer2[2] != 0 || buffer2[3] != 0)
            {
                return null;
            }
            reference = ref buffer2;
            ushort num2 = BinaryPrimitives.ReadUInt16LittleEndian(reference.Slice(6, reference.Length - 6));
            reference = ref buffer2;
            ushort num3 = BinaryPrimitives.ReadUInt16LittleEndian(reference.Slice(20, reference.Length - 20));
            long num4 = (long)num + 24L + num3;
            if (num2 == 0 || num2 > 96 || num4 + (long)num2 * 40L > fileStream.Length)
            {
                return null;
            }
            byte[] array = new byte[num2 * 40];
            fileStream.Seek(num4, SeekOrigin.Begin);
            if (!ReadExact(fileStream, array))
            {
                return null;
            }
            long num5 = 0L;
            var codeSections = new List<(long Offset, long Length)>();
            for (int i = 0; i < num2; i++)
            {
                ReadOnlySpan<byte> readOnlySpan = array.AsSpan(i * 40, 40);
                ref ReadOnlySpan<byte> reference2 = ref readOnlySpan;
                uint num6 = BinaryPrimitives.ReadUInt32LittleEndian(reference2.Slice(8, reference2.Length - 8));
                reference2 = ref readOnlySpan;
                uint num7 = BinaryPrimitives.ReadUInt32LittleEndian(reference2.Slice(16, reference2.Length - 16));
                reference2 = ref readOnlySpan;
                uint num8 = BinaryPrimitives.ReadUInt32LittleEndian(reference2.Slice(20, reference2.Length - 20));
                reference2 = ref readOnlySpan;
                if ((BinaryPrimitives.ReadUInt32LittleEndian(reference2.Slice(36, reference2.Length - 36)) & 0x20000020) != 0 && num7 != 0 && num8 != 0 && num8 < fileStream.Length)
                {
                    long val = ((num6 != 0) ? Math.Min((long)num6, (long)num7) : num7);
                    val = Math.Min(val, fileStream.Length - num8);
                    if (val > 0)
                    {
                        long trimmed = TrimTrailingPeCodePadding(fileStream, num8, val);
                        if (trimmed > 0)
                        {
                            num5 += trimmed;
                            codeSections.Add((num8, trimmed));
                        }
                    }
                }
            }
            if (num5 <= 0)
            {
                return null;
            }
            (bool hasStaticCrt, long mwBytes, List<string> detectedMiddleware) = ScanPeStaticMarkers(fileStream);
            long sdkDeduct = 0L;
            if (hasStaticCrt && num5 > 140000)
            {
                sdkDeduct += Math.Clamp((long)(num5 * 0.22), 110_000L, 480_000L);
            }
            if (mwBytes > 0 && num5 > 180000)
            {
                sdkDeduct += mwBytes;
            }
            long estCode = sdkDeduct > 0 ? Math.Max((long)(num5 * 0.22), num5 - sdkDeduct) : num5;
            long actualSdkDeduct = Math.Max(0L, num5 - estCode);
            int rawFuncs = EstimateX86FunctionCount(fileStream, codeSections);
            int estFuncs = rawFuncs > 0 ? Math.Max(1, (int)Math.Round(rawFuncs * ((double)estCode / num5))) : 0;
            return new CodeSizeEstimate(estCode, num5, "PE .text (est. non-SDK)", actualSdkDeduct, estFuncs, detectedMiddleware);
        }
        catch
        {
            return null;
        }
    }

    private static long TrimTrailingPeCodePadding(FileStream fs, long offset, long length)
    {
        int num = (int)Math.Min(4096L, length);
        byte[] array = new byte[num];
        fs.Seek(offset + length - num, SeekOrigin.Begin);
        int num2 = ReadUpTo(fs, array);
        int num3 = 0;
        for (int num4 = num2 - 1; num4 >= 0; num4--)
        {
            byte b = array[num4];
            if (b != 0 && b != 204 && b != 144)
            {
                break;
            }
            num3++;
        }
        return Math.Max(0L, length - num3);
    }

    private static (bool HasStaticCrt, long MiddlewareBytes, List<string> DetectedMiddleware) ScanPeStaticMarkers(FileStream fs)
    {
        byte[] array = new byte[(int)Math.Min(fs.Length, MaxPeScanBytes)];
        fs.Seek(0L, SeekOrigin.Begin);
        int length = ReadUpTo(fs, array);
        ReadOnlySpan<byte> span = array.AsSpan(0, length);
        bool hasCrt = false;
        foreach (byte[] marker in StaticCrtMarkers)
        {
            if (span.IndexOf(marker) >= 0)
            {
                hasCrt = true;
                break;
            }
        }
        (List<string> labels, long mwBytes) = DetectMiddleware(span, PcMiddlewareSpecs);
        return (hasCrt, mwBytes, labels);
    }

    private static (List<string> Labels, long EstimatedBytes) DetectMiddleware(ReadOnlySpan<byte> span, MiddlewareSpec[] specs)
    {
        var labels = new List<string>();
        long totalBytes = 0L;
        foreach (MiddlewareSpec spec in specs)
        {
            foreach (byte[] marker in spec.Markers)
            {
                if (span.IndexOf(marker) >= 0)
                {
                    labels.Add(spec.Label);
                    totalBytes += spec.EstimatedBytes;
                    break;
                }
            }
        }
        return (labels, totalBytes);
    }

    private static int EstimateX86FunctionCount(FileStream fs, List<(long Offset, long Length)> codeSections)
    {
        if (codeSections.Count == 0)
        {
            return 0;
        }
        const long maxScanTotal = 16L * 1024L * 1024L;
        long scannedBytes = 0L;
        long totalSectionBytes = 0L;
        int prologues = 0;

        foreach ((long off, long len) in codeSections)
        {
            totalSectionBytes += len;
        }
        byte[] buf = new byte[65536];
        foreach ((long off, long len) in codeSections)
        {
            if (scannedBytes >= maxScanTotal)
            {
                break;
            }
            long remaining = Math.Min(len, maxScanTotal - scannedBytes);
            long pos = off;
            byte prev = 0xCC;
            while (remaining > 0)
            {
                int chunk = (int)Math.Min(buf.Length, remaining);
                fs.Seek(pos, SeekOrigin.Begin);
                int n = ReadUpTo(fs, buf.AsSpan(0, chunk));
                if (n <= 0)
                {
                    break;
                }
                for (int i = 0; i < n; i++)
                {
                    byte b0 = buf[i];
                    byte b1 = i + 1 < n ? buf[i + 1] : (byte)0;
                    byte b2 = i + 2 < n ? buf[i + 2] : (byte)0;
                    byte b3 = i + 3 < n ? buf[i + 3] : (byte)0;

                    if (b0 == 0x55 && ((b1 == 0x8B && b2 == 0xEC) || (b1 == 0x89 && b2 == 0xE5)))
                    {
                        prologues++;
                    }
                    else if (prev == 0xCC && (b0 == 0x53 || b0 == 0x56 || b0 == 0x57
                        || (b0 == 0x83 && b1 == 0xEC)
                        || (b0 == 0x81 && b1 == 0xEC)
                        || (b0 == 0x48 && b1 == 0x83 && b2 == 0xEC)
                        || (b0 == 0x48 && b1 == 0x89 && b2 == 0x5C && b3 == 0x24)))
                    {
                        prologues++;
                    }
                    prev = b0;
                }
                pos += n;
                scannedBytes += n;
                remaining -= n;
            }
        }

        if (scannedBytes > 0 && totalSectionBytes > scannedBytes && prologues > 0)
        {
            return (int)Math.Round(prologues * ((double)totalSectionBytes / scannedBytes));
        }
        return prologues;
    }

    private static CodeSizeEstimate? EstimatePs2Rom(string romFilePath, string? chdPeekExePath)
    {
        string text = Path.GetExtension(romFilePath).ToLowerInvariant();
        if (text == ".chd")
        {
            return EstimatePs2FromChd(romFilePath, chdPeekExePath);
        }
        string path = ((text == ".cue") ? (ResolveCueBinaryPath(romFilePath, null) ?? romFilePath) : romFilePath);
        if (!File.Exists(path))
        {
            return null;
        }
        using Iso9660Reader iso9660Reader = Iso9660Reader.TryOpen(path);
        if (iso9660Reader == null)
        {
            return null;
        }
        IsoFileEntry isoFileEntry = iso9660Reader.FindFile("SYSTEM.CNF");
        if ((object)isoFileEntry == null)
        {
            return null;
        }
        byte[] bytes = iso9660Reader.ReadFileBytes(isoFileEntry, 8192L);
        string text2 = ParseBootPath(Encoding.ASCII.GetString(bytes), Boot2Regex);
        IsoFileEntry isoFileEntry2 = SelectBestPs2ElfEntry((!string.IsNullOrWhiteSpace(text2)) ? iso9660Reader.FindFile(text2) : null, iso9660Reader.Entries);
        if ((object)isoFileEntry2 == null || isoFileEntry2.SizeBytes < 64)
        {
            return null;
        }
        return EstimatePs2ElfBytes(iso9660Reader.ReadFileBytes(isoFileEntry2, 33554432L));
    }

    private static CodeSizeEstimate? EstimatePs2FromChd(string chdPath, string? chdPeekExePath)
    {
        string text = ResolveChdIsoPeekPath(chdPeekExePath);
        if (text == null)
        {
            return null;
        }
        List<IsoFileEntry> list = ListChdIsoEntries(text, chdPath);
        if (list.Count == 0)
        {
            return null;
        }
        IsoFileEntry isoFileEntry = FindEntry(list, "SYSTEM.CNF");
        if ((object)isoFileEntry == null)
        {
            return null;
        }
        string text2 = Path.Combine(Path.GetTempPath(), $"golem_est_{Guid.NewGuid():N}");
        Directory.CreateDirectory(text2);
        try
        {
            string text3 = Path.Combine(text2, "SYSTEM.CNF");
            if (!ExtractChdEntry(text, chdPath, isoFileEntry, text3))
            {
                return null;
            }
            string text4 = ParseBootPath(File.ReadAllText(text3, Encoding.ASCII), Boot2Regex);
            IsoFileEntry isoFileEntry2 = SelectBestPs2ElfEntry((!string.IsNullOrWhiteSpace(text4)) ? FindEntry(list, text4) : null, list);
            if ((object)isoFileEntry2 == null || isoFileEntry2.SizeBytes < 64 || isoFileEntry2.SizeBytes > 67108864)
            {
                return null;
            }
            string text5 = Path.Combine(text2, "boot.elf");
            if (!ExtractChdEntry(text, chdPath, isoFileEntry2, text5) || !File.Exists(text5))
            {
                return null;
            }
            return EstimatePs2ElfBytes(ReadFileCapped(text5, 33554432L));
        }
        finally
        {
            try
            {
                Directory.Delete(text2, recursive: true);
            }
            catch
            {
            }
        }
    }

    internal static IsoFileEntry? SelectBestPs2ElfEntry(IsoFileEntry? bootEntry, IReadOnlyList<IsoFileEntry> entries)
    {
        IsoFileEntry? largestElf = (from e in entries
            where e.RelativePath.EndsWith(".ELF", StringComparison.OrdinalIgnoreCase)
                && !e.RelativePath.Contains("STUB", StringComparison.OrdinalIgnoreCase)
                && !e.RelativePath.Contains("NTGUI", StringComparison.OrdinalIgnoreCase)
                && !e.RelativePath.Contains("IRX", StringComparison.OrdinalIgnoreCase)
                && !e.RelativePath.Contains("IOP", StringComparison.OrdinalIgnoreCase)
                && !e.RelativePath.Contains("DEMO", StringComparison.OrdinalIgnoreCase)
                && !e.RelativePath.Contains("DUMMY", StringComparison.OrdinalIgnoreCase)
                && !e.RelativePath.Contains("NETCNF", StringComparison.OrdinalIgnoreCase)
                && !e.RelativePath.Contains("DNAS", StringComparison.OrdinalIgnoreCase)
            orderby e.SizeBytes descending
            select e).FirstOrDefault();

        if (bootEntry is null)
        {
            return largestElf;
        }
        if (largestElf is not null
            && ((bootEntry.SizeBytes < 262144 && largestElf.SizeBytes > bootEntry.SizeBytes)
                || largestElf.SizeBytes > Math.Max(bootEntry.SizeBytes * 2, 524288)))
        {
            return largestElf;
        }
        return bootEntry;
    }

    internal static CodeSizeEstimate? EstimatePs2ElfBytes(ReadOnlySpan<byte> elf)
    {
        if (elf.Length < 52 || elf[0] != 127 || elf[1] != 69 || elf[2] != 76 || elf[3] != 70)
        {
            return null;
        }
        if (elf[4] != 1)
        {
            return null;
        }
        ref ReadOnlySpan<byte> reference = ref elf;
        uint num = BinaryPrimitives.ReadUInt32LittleEndian(reference.Slice(28, reference.Length - 28));
        reference = ref elf;
        uint num2 = BinaryPrimitives.ReadUInt32LittleEndian(reference.Slice(32, reference.Length - 32));
        reference = ref elf;
        ushort num3 = BinaryPrimitives.ReadUInt16LittleEndian(reference.Slice(42, reference.Length - 42));
        reference = ref elf;
        ushort num4 = BinaryPrimitives.ReadUInt16LittleEndian(reference.Slice(44, reference.Length - 44));
        reference = ref elf;
        ushort num5 = BinaryPrimitives.ReadUInt16LittleEndian(reference.Slice(46, reference.Length - 46));
        reference = ref elf;
        ushort num6 = BinaryPrimitives.ReadUInt16LittleEndian(reference.Slice(48, reference.Length - 48));
        reference = ref elf;
        ushort num7 = BinaryPrimitives.ReadUInt16LittleEndian(reference.Slice(50, reference.Length - 50));
        long num8 = 0L;
        long num9 = 0L;
        if (num4 > 0 && num3 >= 32 && num + (long)num4 * (long)num3 <= elf.Length)
        {
            long num10 = 0L;
            long num11 = 0L;
            for (int i = 0; i < num4; i++)
            {
                ReadOnlySpan<byte> readOnlySpan = elf.Slice((int)(num + i * num3), num3);
                if (BinaryPrimitives.ReadUInt32LittleEndian(readOnlySpan) == 1)
                {
                    uint num12 = BinaryPrimitives.ReadUInt32LittleEndian(readOnlySpan.Slice(4));
                    uint num13 = BinaryPrimitives.ReadUInt32LittleEndian(readOnlySpan.Slice(16));
                    uint num14 = BinaryPrimitives.ReadUInt32LittleEndian(readOnlySpan.Slice(24));
                    if (num11 == 0L && num13 != 0)
                    {
                        num10 = num12;
                        num11 = num13;
                    }
                    if ((num14 & 1) != 0 && num13 > num9)
                    {
                        num8 = num12;
                        num9 = num13;
                    }
                }
            }
            if (num9 == 0L)
            {
                num8 = num10;
                num9 = num11;
            }
        }
        long num15 = 0L;
        long num16 = 0L;
        long textSecOffset = 0L;
        long textSecSize = 0L;
        if (num6 > 0 && num5 >= 40 && num2 != 0 && num2 + (long)num6 * (long)num5 <= elf.Length)
        {
            long num17 = 0L;
            long num18 = 0L;
            if (num7 < num6)
            {
                ReadOnlySpan<byte> readOnlySpan2 = elf.Slice((int)(num2 + num7 * num5), num5);
                num17 = BinaryPrimitives.ReadUInt32LittleEndian(readOnlySpan2.Slice(16));
                num18 = BinaryPrimitives.ReadUInt32LittleEndian(readOnlySpan2.Slice(20));
            }
            for (int j = 0; j < num6; j++)
            {
                ReadOnlySpan<byte> readOnlySpan3 = elf.Slice((int)(num2 + j * num5), num5);
                uint num19 = BinaryPrimitives.ReadUInt32LittleEndian(readOnlySpan3);
                uint num20 = BinaryPrimitives.ReadUInt32LittleEndian(readOnlySpan3.Slice(4));
                uint num21 = BinaryPrimitives.ReadUInt32LittleEndian(readOnlySpan3.Slice(8));
                uint secOff = BinaryPrimitives.ReadUInt32LittleEndian(readOnlySpan3.Slice(16));
                uint num22 = BinaryPrimitives.ReadUInt32LittleEndian(readOnlySpan3.Slice(20));
                if (num20 == 8 || (num21 & 4) == 0 || num22 == 0)
                {
                    continue;
                }
                num15 += num22;
                if (num17 > 0 && num17 + num19 < num17 + num18 && num17 + num19 < elf.Length)
                {
                    string text = ReadNullTerminatedAscii(elf, (int)(num17 + num19));
                    if (text.Equals(".text", StringComparison.OrdinalIgnoreCase) || text.Equals(".vutext", StringComparison.OrdinalIgnoreCase))
                    {
                        num16 += num22;
                        if (text.Equals(".text", StringComparison.OrdinalIgnoreCase) && secOff < elf.Length)
                        {
                            textSecOffset = secOff;
                            textSecSize = num22;
                        }
                    }
                }
            }
        }
        long num23 = 0L;
        int rawFuncs = 0;
        long num24 = ((num16 > 0) ? num16 : num15);
        if (num24 > 0 && (num9 == 0L || num24 < (long)((double)num9 * 0.95)))
        {
            num23 = num24;
            if (textSecSize > 0 && textSecOffset < elf.Length)
            {
                long spanLen = Math.Min(textSecSize, elf.Length - textSecOffset);
                (_, rawFuncs) = ScanMipsCodeBlocksWithFuncs(elf.Slice((int)textSecOffset, (int)spanLen), bigEndian: false);
            }
            else if (num9 > 0 && num8 < elf.Length)
            {
                long spanLen = Math.Min(num9, elf.Length - num8);
                (_, rawFuncs) = ScanMipsCodeBlocksWithFuncs(elf.Slice((int)num8, (int)spanLen), bigEndian: false);
            }
        }
        else if (num9 > 0 && num8 < elf.Length)
        {
            long num25 = Math.Min(num9, elf.Length - num8);
            (num23, rawFuncs) = ScanMipsCodeSpanLittleEndianWithFuncs(elf.Slice((int)num8, (int)num25));
        }
        else if (num24 > 0)
        {
            num23 = num24;
        }
        if (num23 <= 0)
        {
            return null;
        }
        (List<string> detectedMiddleware, long mwBytes) = DetectMiddleware(elf, ConsoleMiddlewareSpecs);
        long baseSdk = num23 > 300_000 ? Math.Clamp((long)(num23 * 0.16), 120_000L, 420_000L) : 0L;
        long sdkDeduct = Math.Min((long)(num23 * 0.72), baseSdk + (num23 > 300_000 ? mwBytes : 0L));
        long estBytes = Math.Max((long)(num23 * 0.25), num23 - sdkDeduct);
        long actualDeduct = Math.Max(0L, num23 - estBytes);
        int estFuncs = rawFuncs > 0 ? Math.Max(1, (int)Math.Round(rawFuncs * ((double)estBytes / num23))) : 0;
        return new CodeSizeEstimate(estBytes, num23, "PS2 ELF .text (est.)", actualDeduct, estFuncs, detectedMiddleware);
    }

    private static CodeSizeEstimate? EstimatePs1Rom(string romFilePath, IReadOnlyList<string>? companionFiles, string? chdPeekExePath)
    {
        string text = Path.GetExtension(romFilePath).ToLowerInvariant();
        if (text == ".chd")
        {
            return EstimatePs1FromChd(romFilePath, chdPeekExePath);
        }
        string path = ((text == ".cue") ? (ResolveCueBinaryPath(romFilePath, companionFiles) ?? romFilePath) : romFilePath);
        if (!File.Exists(path))
        {
            return null;
        }
        using Iso9660Reader iso9660Reader = Iso9660Reader.TryOpen(path);
        if (iso9660Reader == null)
        {
            return null;
        }
        IsoFileEntry isoFileEntry = iso9660Reader.FindFile("SYSTEM.CNF");
        if ((object)isoFileEntry == null)
        {
            return null;
        }
        byte[] bytes = iso9660Reader.ReadFileBytes(isoFileEntry, 8192L);
        string text2 = ParseBootPath(Encoding.ASCII.GetString(bytes), Boot1Regex);
        if (string.IsNullOrWhiteSpace(text2))
        {
            return null;
        }
        IsoFileEntry? isoFileEntry2 = iso9660Reader.FindFile(text2);
        if ((object)isoFileEntry2 == null)
        {
            return null;
        }
        byte[] bootData = iso9660Reader.ReadFileBytes(isoFileEntry2, Math.Min(isoFileEntry2.SizeBytes, 4L * 1024L * 1024L));
        long bootCodeBytes = ExtractPsxExeCodeSize(bootData.AsSpan(0, Math.Min(2048, bootData.Length)), isoFileEntry2.SizeBytes);
        if (bootCodeBytes <= 0)
        {
            return null;
        }
        int bootFuncs = 0;
        if (bootData.Length > 2048)
        {
            (_, bootFuncs) = ScanMipsCodeBlocksWithFuncs(bootData.AsSpan(2048), bigEndian: false);
        }
        (List<string> detectedMiddleware, long mwBytes) = DetectMiddleware(bootData, ConsoleMiddlewareSpecs);
        (long overlayBytes, int overlayFuncs) = EstimatePs1SecondaryOverlays(iso9660Reader, isoFileEntry2.RelativePath);
        long rawBytes = bootCodeBytes + overlayBytes;
        int rawFuncs = bootFuncs + overlayFuncs;
        long baseSdk = rawBytes > 160_000 ? Math.Clamp((long)(rawBytes * 0.16), 48_000L, 180_000L) : 0L;
        long sdkDeduct = Math.Min((long)(rawBytes * 0.72), baseSdk + (rawBytes > 160_000 ? mwBytes : 0L));
        long estBytes = Math.Max((long)(rawBytes * 0.25), rawBytes - sdkDeduct);
        long actualDeduct = Math.Max(0L, rawBytes - estBytes);
        int estFuncs = rawFuncs > 0 ? Math.Max(1, (int)Math.Round(rawFuncs * ((double)estBytes / rawBytes))) : 0;
        return new CodeSizeEstimate(estBytes, rawBytes, "PS1 PS-X EXE (est.)", actualDeduct, estFuncs, detectedMiddleware);
    }

    private static (long Bytes, int Funcs) EstimatePs1SecondaryOverlays(Iso9660Reader reader, string bootRelativePath)
    {
        long total = 0L;
        int totalFuncs = 0;
        long totalRead = 0L;
        int checkedCount = 0;
        const long maxOverlayTotalRead = 16L * 1024L * 1024L;

        foreach (IsoFileEntry entry in reader.Entries)
        {
            if (checkedCount >= 32 || totalRead >= maxOverlayTotalRead)
            {
                break;
            }
            if (string.Equals(entry.RelativePath, bootRelativePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (entry.SizeBytes < 4096 || entry.SizeBytes > 4L * 1024L * 1024L)
            {
                continue;
            }
            string ext = Path.GetExtension(entry.RelativePath);
            if (!ext.Equals(".OVL", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".DLL", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".EXE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            checkedCount++;
            long budget = Math.Min(entry.SizeBytes, maxOverlayTotalRead - totalRead);
            byte[] data = reader.ReadFileBytes(entry, budget);
            totalRead += data.Length;
            if (data.Length < 64)
            {
                continue;
            }
            if (data.Length >= 32 && Encoding.ASCII.GetString(data.AsSpan(0, 8)) == "PS-X EXE")
            {
                long ovlSize = ExtractPsxExeCodeSize(data.AsSpan(0, Math.Min(2048, data.Length)), entry.SizeBytes);
                if (ovlSize > 0)
                {
                    total += ovlSize;
                    if (data.Length > 2048)
                    {
                        (_, int f) = ScanMipsCodeBlocksWithFuncs(data.AsSpan(2048), bigEndian: false);
                        totalFuncs += f;
                    }
                }
            }
            else
            {
                (long bytes, int funcs) = ScanMipsCodeBlocksWithFuncs(data, bigEndian: false);
                total += bytes;
                totalFuncs += funcs;
            }
        }
        return (total, totalFuncs);
    }

    private static long ExtractPsxExeCodeSize(ReadOnlySpan<byte> header, long fallbackFileSize)
    {
        long num = 0L;
        if (header.Length >= 32 && Encoding.ASCII.GetString(header.Slice(0, 8)) == "PS-X EXE")
        {
            uint num2 = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(28, header.Length - 28));
            if (num2 != 0 && (fallbackFileSize <= 0 || num2 <= fallbackFileSize))
            {
                num = num2;
            }
        }
        if (num <= 0 && fallbackFileSize > 2048)
        {
            num = fallbackFileSize - 2048;
        }
        return num;
    }

    private static CodeSizeEstimate? EstimatePs1FromChd(string chdPath, string? chdPeekExePath)
    {
        string text = ResolveChdIsoPeekPath(chdPeekExePath);
        if (text == null)
        {
            return null;
        }
        List<IsoFileEntry> list = ListChdIsoEntries(text, chdPath);
        if (list.Count == 0)
        {
            return null;
        }
        IsoFileEntry isoFileEntry = FindEntry(list, "SYSTEM.CNF");
        if ((object)isoFileEntry == null)
        {
            return null;
        }
        string text2 = Path.Combine(Path.GetTempPath(), $"golem_est_{Guid.NewGuid():N}");
        Directory.CreateDirectory(text2);
        try
        {
            string text3 = Path.Combine(text2, "SYSTEM.CNF");
            if (!ExtractChdEntry(text, chdPath, isoFileEntry, text3))
            {
                return null;
            }
            string text4 = ParseBootPath(File.ReadAllText(text3, Encoding.ASCII), Boot1Regex);
            if (string.IsNullOrWhiteSpace(text4))
            {
                return null;
            }
            IsoFileEntry isoFileEntry2 = FindEntry(list, text4);
            if ((object)isoFileEntry2 == null || isoFileEntry2.SizeBytes > 33554432)
            {
                return null;
            }
            string text5 = Path.Combine(text2, "psxboot.exe");
            if (!ExtractChdEntry(text, chdPath, isoFileEntry2, text5) || !File.Exists(text5))
            {
                return null;
            }
            return EstimatePsxExeHeader(ReadFileCapped(text5, 2048L), isoFileEntry2.SizeBytes);
        }
        finally
        {
            try
            {
                Directory.Delete(text2, recursive: true);
            }
            catch
            {
            }
        }
    }

    internal static CodeSizeEstimate? EstimatePsxExeHeader(ReadOnlySpan<byte> header, long fallbackFileSize)
    {
        long num = ExtractPsxExeCodeSize(header, fallbackFileSize);
        if (num <= 0)
        {
            return null;
        }
        long num3 = ((num > 160000) ? Math.Clamp((long)((double)num * 0.16), 48000L, 180000L) : 0);
        long estBytes = Math.Max((long)((double)num * 0.25), num - num3);
        return new CodeSizeEstimate(estBytes, num, "PS1 PS-X EXE (est.)", Math.Max(0L, num - estBytes));
    }

    private static CodeSizeEstimate? EstimateN64Rom(string romFilePath)
    {
        using FileStream fileStream = new FileStream(romFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fileStream.Length <= 8192)
        {
            return null;
        }
        Span<byte> span = stackalloc byte[4];
        if (!ReadExact(fileStream, span))
        {
            return null;
        }
        int swapMode = DetectN64SwapMode(span);
        if (swapMode < 0)
        {
            return null;
        }
        long scanLimit = Math.Min(fileStream.Length, MaxN64ScanBytes);
        fileStream.Seek(4096L, SeekOrigin.Begin);
        byte[] blockBuf = new byte[MipsBlockBytes];
        byte[] headerBuf = new byte[(int)Math.Min(262144L, scanLimit - 4096)];
        int headerFilled = 0;
        long matchedCodeBytes = 0L;
        int rawFuncs = 0;
        while (fileStream.Position < scanLimit)
        {
            int toRead = (int)Math.Min(MipsBlockBytes, scanLimit - fileStream.Position);
            int bytesRead = ReadUpTo(fileStream, blockBuf.AsSpan(0, toRead));
            if (bytesRead < 64)
            {
                break;
            }
            int alignedLen = bytesRead & -4;
            ConvertN64BlockToBigEndian(blockBuf.AsSpan(0, alignedLen), swapMode);
            if (headerFilled < headerBuf.Length)
            {
                int copyLen = Math.Min(alignedLen, headerBuf.Length - headerFilled);
                blockBuf.AsSpan(0, copyLen).CopyTo(headerBuf.AsSpan(headerFilled));
                headerFilled += copyLen;
            }
            if (InspectMipsCodeBlock(blockBuf.AsSpan(0, alignedLen), bigEndian: true, out int blockFuncs))
            {
                matchedCodeBytes += alignedLen;
                rawFuncs += blockFuncs;
            }
        }
        long rawCodeBytes = matchedCodeBytes;
        if (rawCodeBytes < 196608 && headerFilled >= 16)
        {
            long compressedEst = ScanN64CompressedHeader(headerBuf.AsSpan(0, headerFilled));
            if (compressedEst > 0)
            {
                rawCodeBytes += compressedEst;
            }
        }
        if (rawCodeBytes <= 0)
        {
            return null;
        }
        if (rawFuncs <= 0)
        {
            rawFuncs = Math.Max(1, (int)(rawCodeBytes / 360));
        }
        long sdkDeduct = rawCodeBytes > 180_000 ? Math.Clamp((long)(rawCodeBytes * 0.10), 48_000L, 140_000L) : 0L;
        long estBytes = Math.Max((long)(rawCodeBytes * 0.25), rawCodeBytes - sdkDeduct);
        long actualDeduct = Math.Max(0L, rawCodeBytes - estBytes);
        int estFuncs = rawFuncs > 0 ? Math.Max(1, (int)Math.Round(rawFuncs * ((double)estBytes / rawCodeBytes))) : 0;
        return new CodeSizeEstimate(estBytes, rawCodeBytes, "N64 MIPS scan (est.)", actualDeduct, estFuncs);
    }

    private static int DetectN64SwapMode(ReadOnlySpan<byte> magic)
    {
        if (magic[0] == 128 && magic[1] == 55 && magic[2] == 18 && magic[3] == 64)
        {
            return 0;
        }
        if (magic[0] == 55 && magic[1] == 128 && magic[2] == 64 && magic[3] == 18)
        {
            return 1;
        }
        if (magic[0] == 64 && magic[1] == 18 && magic[2] == 55 && magic[3] == 128)
        {
            return 2;
        }
        return -1;
    }

    private static void ConvertN64BlockToBigEndian(Span<byte> data, int swapMode)
    {
        switch (swapMode)
        {
        case 1:
        {
            for (int j = 0; j + 1 < data.Length; j += 2)
            {
                ref byte reference = ref data[j];
                ref byte reference4 = ref data[j + 1];
                byte b2 = data[j + 1];
                byte b = data[j];
                reference = b2;
                reference4 = b;
            }
            break;
        }
        case 2:
        {
            for (int i = 0; i + 3 < data.Length; i += 4)
            {
                ref byte reference = ref data[i];
                ref byte reference2 = ref data[i + 3];
                byte b = data[i + 3];
                byte b2 = data[i];
                reference = b;
                reference2 = b2;
                reference = ref data[i + 1];
                ref byte reference3 = ref data[i + 2];
                b2 = data[i + 2];
                b = data[i + 1];
                reference = b2;
                reference3 = b;
            }
            break;
        }
        }
    }

    private static long ScanN64CompressedHeader(ReadOnlySpan<byte> buf)
    {
        ReadOnlySpan<byte> readOnlySpan = "Yaz0"u8;
        ReadOnlySpan<byte> readOnlySpan2 = "Yay0"u8;
        ReadOnlySpan<byte> readOnlySpan3 = "MIO0"u8;
        long num = 0L;
        byte[][] array = new byte[3][]
        {
            readOnlySpan.ToArray(),
            readOnlySpan2.ToArray(),
            readOnlySpan3.ToArray()
        };
        foreach (byte[] array2 in array)
        {
            int num2 = buf.IndexOf(array2);
            if (num2 >= 0 && num2 + 8 <= buf.Length)
            {
                int num3 = num2 + 4;
                uint num4 = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(num3, buf.Length - num3));
                if (num4 >= 65536 && num4 <= 12582912 && num4 > num)
                {
                    num = num4;
                }
            }
        }
        if (num <= 0)
        {
            return 0L;
        }
        return (long)((double)num * 0.65);
    }

    private static (long Bytes, int Funcs) ScanMipsCodeSpanLittleEndianWithFuncs(ReadOnlySpan<byte> data)
    {
        (long matched, int funcs) = ScanMipsCodeBlocksWithFuncs(data, bigEndian: false);
        if (matched <= 0)
        {
            long fallbackBytes = Math.Min(data.Length, 262144L);
            return (fallbackBytes, Math.Max(1, (int)(fallbackBytes / 340)));
        }
        return (matched, funcs);
    }

    private static (long Bytes, int Funcs) ScanMipsCodeBlocksWithFuncs(ReadOnlySpan<byte> data, bool bigEndian)
    {
        long matched = 0L;
        int totalFuncs = 0;
        for (int i = 0; i + 64 <= data.Length; i += MipsBlockBytes)
        {
            int blockLen = Math.Min(MipsBlockBytes, data.Length - i) & -4;
            if (blockLen < 64)
            {
                break;
            }
            if (InspectMipsCodeBlock(data.Slice(i, blockLen), bigEndian, out int blockFuncs))
            {
                matched += blockLen;
                totalFuncs += blockFuncs;
            }
        }
        return (matched, totalFuncs);
    }

    private static bool InspectMipsCodeBlock(ReadOnlySpan<byte> block, bool bigEndian, out int estimatedFuncs)
    {
        estimatedFuncs = 0;
        int words = block.Length / 4;
        if (words < 16)
        {
            return false;
        }
        int nonzero = 0;
        int prologues = 0;
        int jrRa = 0;
        int spRaOps = 0;
        int jal = 0;
        int validStrict = 0;
        int ascii4 = 0;
        for (int i = 0; i + 3 < block.Length; i += 4)
        {
            uint w = bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i, 4))
                : BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(i, 4));
            if (w == 0u || w == uint.MaxValue)
            {
                continue;
            }
            nonzero++;
            if (w == 0x03E00008u)
            {
                jrRa++;
            }
            if ((w & 0xFFFF8000u) == 0x27BD8000u)
            {
                prologues++;
            }
            uint hi16 = w >> 16;
            if (hi16 is 0xAFBFu or 0xFFBFu or 0x8FBFu or 0xDFBFu)
            {
                spRaOps++;
            }
            uint op = w >> 26;
            if (op == 3u)
            {
                jal++;
            }
            if (op == 0u)
            {
                uint funct = w & 0x3Fu;
                if (funct is 0u or 2u or 3u or 4u or 6u or 7u or 8u or 9u
                    or 16u or 18u or 24u or 25u or 26u or 27u
                    or 32u or 33u or 34u or 35u or 36u or 37u or 38u or 39u
                    or 42u or 43u or 45u)
                {
                    validStrict++;
                }
            }
            else if ((op >= 1u && op <= 15u)
                || op is 17u or 20u or 21u or 32u or 33u or 35u or 36u or 37u or 40u or 41u or 43u or 49u or 53u or 57u or 61u)
            {
                validStrict++;
            }
            if (IsFourAsciiChars(block.Slice(i, 4)))
            {
                ascii4++;
            }
        }
        if (nonzero < words / 8)
        {
            return false;
        }
        if (ascii4 > nonzero * 0.40)
        {
            return false;
        }
        double ratio = (double)validStrict / nonzero;
        if (ratio < 0.72)
        {
            return false;
        }
        int sig = prologues + jrRa + spRaOps;
        bool isCode = (sig >= 2 && ratio >= 0.78)
            || sig >= 4
            || (sig >= 1 && jal >= 4 && ratio >= 0.82);
        if (isCode)
        {
            estimatedFuncs = prologues > 0 ? Math.Max(prologues, (prologues + jrRa) / 2) : jrRa;
        }
        return isCode;
    }

    private static bool IsFourAsciiChars(ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < 4; i++)
        {
            switch (bytes[i])
            {
            case 0:
            case 32:
            case 33:
            case 34:
            case 35:
            case 36:
            case 37:
            case 38:
            case 39:
            case 40:
            case 41:
            case 42:
            case 43:
            case 44:
            case 45:
            case 46:
            case 47:
            case 48:
            case 49:
            case 50:
            case 51:
            case 52:
            case 53:
            case 54:
            case 55:
            case 56:
            case 57:
            case 58:
            case 59:
            case 60:
            case 61:
            case 62:
            case 63:
            case 64:
            case 65:
            case 66:
            case 67:
            case 68:
            case 69:
            case 70:
            case 71:
            case 72:
            case 73:
            case 74:
            case 75:
            case 76:
            case 77:
            case 78:
            case 79:
            case 80:
            case 81:
            case 82:
            case 83:
            case 84:
            case 85:
            case 86:
            case 87:
            case 88:
            case 89:
            case 90:
            case 91:
            case 92:
            case 93:
            case 94:
            case 95:
            case 96:
            case 97:
            case 98:
            case 99:
            case 100:
            case 101:
            case 102:
            case 103:
            case 104:
            case 105:
            case 106:
            case 107:
            case 108:
            case 109:
            case 110:
            case 111:
            case 112:
            case 113:
            case 114:
            case 115:
            case 116:
            case 117:
            case 118:
            case 119:
            case 120:
            case 121:
            case 122:
            case 123:
            case 124:
            case 125:
            case 126:
                continue;
            }
            return false;
        }
        if (bytes[0] >= 32)
        {
            return bytes[1] >= 32;
        }
        return false;
    }

    private static string? ParseBootPath(string systemCnfText, Regex regex)
    {
        Match match = regex.Match(systemCnfText);
        if (!match.Success)
        {
            return null;
        }
        return match.Groups[1].Value.Trim().Trim('"', '\'').Replace('\\', '/')
            .TrimStart('/');
    }

    private static string? ResolveCueBinaryPath(string cuePath, IReadOnlyList<string>? companionFiles)
    {
        if (File.Exists(cuePath))
        {
            try
            {
                string directoryName = Path.GetDirectoryName(cuePath);
                string input = File.ReadAllText(cuePath);
                Match match = CueFileRegex.Match(input);
                if (match.Success)
                {
                    string path = ((!string.IsNullOrEmpty(match.Groups[1].Value)) ? match.Groups[1].Value : match.Groups[2].Value);
                    string fullPath = Path.GetFullPath(Path.Combine(directoryName, path));
                    if (File.Exists(fullPath))
                    {
                        return fullPath;
                    }
                }
            }
            catch
            {
            }
        }
        if (companionFiles != null)
        {
            foreach (string companionFile in companionFiles)
            {
                if (!string.IsNullOrWhiteSpace(companionFile) && companionFile.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) && File.Exists(companionFile))
                {
                    return companionFile;
                }
            }
        }
        return null;
    }

    private static string? ResolveChdIsoPeekPath(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            return overridePath;
        }
        string buildDir = Path.Combine(ToolchainManagerService.ResolveGolemRoot(), "toolchain", "bundled", "ps2-chd", "build");
        if (!OperatingSystem.IsWindows())
        {
            string unixPeek = Path.Combine(buildDir, "chd_iso_peek");
            if (File.Exists(unixPeek)) return unixPeek;
        }
        string text = Path.Combine(buildDir, "chd_iso_peek.exe");
        if (!File.Exists(text))
        {
            return null;
        }
        return text;
    }

    private static List<IsoFileEntry> ListChdIsoEntries(string peekExe, string chdPath)
    {
        List<IsoFileEntry> list = new List<IsoFileEntry>();
        try
        {
            using Process process = Process.Start(new ProcessStartInfo
            {
                FileName = peekExe,
                Arguments = "\"" + chdPath + "\" list",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process == null)
            {
                return list;
            }
            string text = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(15000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                }
                return list;
            }
            if (process.ExitCode != 0)
            {
                return list;
            }
            string[] array = text.Split('\n');
            for (int i = 0; i < array.Length; i++)
            {
                string text2 = array[i].TrimEnd('\r');
                if (!string.IsNullOrWhiteSpace(text2) && !text2.StartsWith('#'))
                {
                    string[] array2 = text2.Split('\t');
                    if (array2.Length >= 3 && uint.TryParse(array2[1], out var result) && long.TryParse(array2[2], out var result2))
                    {
                        list.Add(new IsoFileEntry(array2[0].Replace('\\', '/'), result, result2));
                    }
                }
            }
        }
        catch
        {
        }
        return list;
    }

    private static bool ExtractChdEntry(string peekExe, string chdPath, IsoFileEntry entry, string outFilePath)
    {
        try
        {
            using Process process = Process.Start(new ProcessStartInfo
            {
                FileName = peekExe,
                Arguments = $"\"{chdPath}\" extract {entry.Lba} {entry.SizeBytes} \"{outFilePath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process == null)
            {
                return false;
            }
            if (!process.WaitForExit(15000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                }
                return false;
            }
            return process.ExitCode == 0 && File.Exists(outFilePath);
        }
        catch
        {
            return false;
        }
    }

    private static IsoFileEntry? FindEntry(IReadOnlyList<IsoFileEntry> entries, string relPath)
    {
        string target = relPath.Replace('\\', '/').TrimStart('/');
        return entries.FirstOrDefault((IsoFileEntry e) => string.Equals(e.RelativePath, target, StringComparison.OrdinalIgnoreCase)) ?? entries.FirstOrDefault((IsoFileEntry e) => string.Equals(Path.GetFileName(e.RelativePath), Path.GetFileName(target), StringComparison.OrdinalIgnoreCase));
    }

    private static byte[] ReadFileCapped(string path, long maxBytes)
    {
        using FileStream fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int num = (int)Math.Min(fileStream.Length, maxBytes);
        byte[] array = new byte[num];
        int num2 = ReadUpTo(fileStream, array);
        return (num2 == num) ? array : array[..num2];
    }

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> buf, int offset)
    {
        int i;
        for (i = offset; i < buf.Length && buf[i] != 0; i++)
        {
        }
        return Encoding.ASCII.GetString(buf.Slice(offset, i - offset));
    }

    private static bool ReadExact(Stream s, Span<byte> buffer)
    {
        int num2;
        for (int i = 0; i < buffer.Length; i += num2)
        {
            int num = i;
            num2 = s.Read(buffer.Slice(num, buffer.Length - num));
            if (num2 <= 0)
            {
                return false;
            }
        }
        return true;
    }

    private static int ReadUpTo(Stream s, Span<byte> buffer)
    {
        int i;
        int num2;
        for (i = 0; i < buffer.Length; i += num2)
        {
            int num = i;
            num2 = s.Read(buffer.Slice(num, buffer.Length - num));
            if (num2 <= 0)
            {
                break;
            }
        }
        return i;
    }

    public static void RunSelfTest()
    {
        string text = Path.Combine(Path.GetTempPath(), $"golem_est_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(text);
        try
        {
            string text2 = Path.Combine(text, "TestGame.exe");
            File.WriteAllBytes(text2, BuildSyntheticPe32(65536, 262144));
            CodeSizeEstimate codeSizeEstimate = EstimateForRom("pc", text2);
            if ((object)codeSizeEstimate == null || codeSizeEstimate.RawCodeSectionBytes != 65536 || codeSizeEstimate.EstimatedCodeBytes != 65536)
            {
                throw new InvalidOperationException($"PE estimate self-test failed: {codeSizeEstimate}");
            }
            CodeSizeEstimate codeSizeEstimate2 = EstimatePs2ElfBytes(BuildSyntheticElf32(1500000, 2000000, withSections: true));
            if ((object)codeSizeEstimate2 == null || codeSizeEstimate2.RawCodeSectionBytes != 1500000 || codeSizeEstimate2.EstimatedCodeBytes >= 1500000 || codeSizeEstimate2.EstimatedFunctionCount <= 0)
            {
                throw new InvalidOperationException($"PS2 sectioned ELF self-test failed: {codeSizeEstimate2}");
            }
            byte[] mwElf = BuildSyntheticElf32(1500000, 2000000, withSections: true);
            Encoding.ASCII.GetBytes("RwEngine").CopyTo(mwElf.AsSpan(0x1000 + 1500000));
            Encoding.ASCII.GetBytes("hkWorld").CopyTo(mwElf.AsSpan(0x1000 + 1500000 + 32));
            CodeSizeEstimate? mwEst = EstimatePs2ElfBytes(mwElf);
            if (mwEst is null
                || mwEst.EstimatedSdkBytes <= codeSizeEstimate2.EstimatedSdkBytes
                || mwEst.DetectedMiddleware is null
                || !mwEst.DetectedMiddleware.Contains("RenderWare")
                || !mwEst.DetectedMiddleware.Contains("Havok"))
            {
                throw new InvalidOperationException($"PS2 middleware deduction self-test failed: {mwEst}");
            }
            CodeSizeEstimate codeSizeEstimate3 = EstimatePs2ElfBytes(BuildSyntheticElf32(131072, 524288, withSections: false));
            if ((object)codeSizeEstimate3 == null || codeSizeEstimate3.RawCodeSectionBytes < 122880 || codeSizeEstimate3.RawCodeSectionBytes > 163840 || codeSizeEstimate3.EstimatedFunctionCount <= 0)
            {
                throw new InvalidOperationException($"PS2 fused ELF self-test failed: {codeSizeEstimate3}");
            }
            string peMwPath = Path.Combine(text, "TestGameMw.exe");
            byte[] peMw = BuildSyntheticPe32(600_000, 262_144);
            Encoding.ASCII.GetBytes("__tmainCRTStartup").CopyTo(peMw.AsSpan(0x400 + 600_000));
            Encoding.ASCII.GetBytes("Conitec").CopyTo(peMw.AsSpan(0x400 + 600_000 + 40));
            File.WriteAllBytes(peMwPath, peMw);
            CodeSizeEstimate? peMwEst = EstimateForRom("pc", peMwPath);
            if (peMwEst is null
                || peMwEst.EstimatedSdkBytes <= 100_000
                || peMwEst.DetectedMiddleware is null
                || !peMwEst.DetectedMiddleware.Contains("Acknex"))
            {
                throw new InvalidOperationException($"PE CRT+middleware deduction self-test failed: {peMwEst}");
            }
            string text3 = Path.Combine(text, "TestPs1.iso");
            File.WriteAllBytes(text3, BuildSyntheticPs1Iso(655360));
            CodeSizeEstimate codeSizeEstimate4 = EstimateForRom("ps1", text3);
            if ((object)codeSizeEstimate4 == null || codeSizeEstimate4.RawCodeSectionBytes != 655360 || codeSizeEstimate4.EstimatedCodeBytes >= 655360)
            {
                throw new InvalidOperationException($"PS1 ISO estimate self-test failed: {codeSizeEstimate4}");
            }
            string text4 = Path.Combine(text, "TestN64.v64");
            File.WriteAllBytes(text4, BuildSyntheticN64V64(262144, 1048576));
            CodeSizeEstimate codeSizeEstimate5 = EstimateForRom("n64", text4);
            if ((object)codeSizeEstimate5 == null || codeSizeEstimate5.RawCodeSectionBytes < 245760 || codeSizeEstimate5.RawCodeSectionBytes > 286720)
            {
                throw new InvalidOperationException($"N64 v64 estimate self-test failed: {codeSizeEstimate5}");
            }
            string n64NoisyPath = Path.Combine(text, "TestN64Noisy.v64");
            byte[] noisyV64 = BuildSyntheticN64V64(262144, 256 * 1024 + 4096 + 2 * 1024 * 1024);
            new Random(42).NextBytes(noisyV64.AsSpan(0x1000 + 262144));
            File.WriteAllBytes(n64NoisyPath, noisyV64);
            CodeSizeEstimate? noisyEst = EstimateForRom("n64", n64NoisyPath);
            if (noisyEst is null || noisyEst.EstimatedCodeBytes < 180000 || noisyEst.EstimatedCodeBytes > 290000)
            {
                throw new InvalidOperationException($"N64 noisy asset rejection self-test failed: {noisyEst}");
            }
            var bootEntry = new IsoFileEntry("SLUS_213.90", 100, 570380);
            var realGameElf = new IsoFileEntry("URBAN/URBAN.ELF", 200, 6814824);
            IsoFileEntry? pickedElf = SelectBestPs2ElfEntry(bootEntry, new[] { bootEntry, realGameElf });
            if (pickedElf is null || !string.Equals(pickedElf.RelativePath, "URBAN/URBAN.ELF", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"PS2 secondary game ELF selection self-test failed: {pickedElf?.RelativePath}");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(text, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static byte[] BuildSyntheticPe32(int textBytes, int rdataBytes)
    {
        int peOff = 0x80;
        int secOff = peOff + 24 + 224;
        int textRawPtr = 0x400;
        int rdataRawPtr = textRawPtr + textBytes;
        byte[] img = new byte[rdataRawPtr + rdataBytes];

        img[0] = (byte)'M'; img[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(img.AsSpan(0x3C), peOff);
        img[peOff] = (byte)'P'; img[peOff + 1] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(peOff + 4), 0x014C);
        BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(peOff + 6), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(peOff + 20), 224);
        BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(peOff + 24), 0x010B);

        // .text
        Encoding.ASCII.GetBytes(".text").CopyTo(img.AsSpan(secOff));
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(secOff + 8), (uint)textBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(secOff + 16), (uint)textBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(secOff + 20), (uint)textRawPtr);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(secOff + 36), 0x60000020u);

        // .rdata
        int s2 = secOff + 40;
        Encoding.ASCII.GetBytes(".rdata").CopyTo(img.AsSpan(s2));
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(s2 + 8), (uint)rdataBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(s2 + 16), (uint)rdataBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(s2 + 20), (uint)rdataRawPtr);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(s2 + 36), 0x40000040u);

        img[textRawPtr + textBytes - 1] = 0xC3; // ret at end so padding isn't trimmed
        return img;
    }

    private static byte[] BuildSyntheticElf32(int textSize, int dataSize, bool withSections)
    {
        int loadOff = 0x1000;
        int shOff = loadOff + textSize + dataSize;
        int shNum = withSections ? 4 : 0;
        int strSize = 32;
        byte[] elf = new byte[shOff + (withSections ? strSize + shNum * 40 : 0)];

        elf[0] = 0x7F; elf[1] = (byte)'E'; elf[2] = (byte)'L'; elf[3] = (byte)'F';
        elf[4] = 1; elf[5] = 1; elf[6] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(28), 52);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(42), 32);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(44), 1);

        // PT_LOAD
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(52 + 0), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(52 + 4), (uint)loadOff);
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(52 + 8), 0x100000);
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(52 + 16), (uint)(textSize + dataSize));
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(52 + 24), 7);

        FillSyntheticMipsWords(elf.AsSpan(loadOff, textSize), bigEndian: false);

        if (withSections)
        {
            int shstrOff = shOff;
            int tableOff = shOff + strSize;
            Encoding.ASCII.GetBytes("\0.text\0.rodata\0.shstrtab\0").CopyTo(elf.AsSpan(shstrOff));

            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(32), (uint)tableOff);
            BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(46), 40);
            BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(48), 4);
            BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(50), 3);

            // [1] .text
            int s1 = tableOff + 40;
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s1 + 0), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s1 + 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s1 + 8), 6); // SHF_ALLOC | SHF_EXECINSTR
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s1 + 16), (uint)loadOff);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s1 + 20), (uint)textSize);

            // [2] .rodata
            int s2 = tableOff + 80;
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s2 + 0), 7);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s2 + 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s2 + 8), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s2 + 16), (uint)(loadOff + textSize));
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s2 + 20), (uint)dataSize);

            // [3] .shstrtab
            int s3 = tableOff + 120;
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s3 + 0), 15);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s3 + 4), 3);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s3 + 16), (uint)shstrOff);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s3 + 20), (uint)strSize);
        }
        return elf;
    }

    private static byte[] BuildSyntheticPs1Iso(int psxTextSize)
    {
        const uint pvdLba = 16;
        const uint rootLba = 18;
        const uint cnfLba = 19;
        const uint exeLba = 20;
        int exeFileBytes = 2048 + psxTextSize;
        int totalSectors = (int)exeLba + ((exeFileBytes + 2047) / 2048) + 2;
        byte[] iso = new byte[totalSectors * 2048];

        int pvdOff = (int)(pvdLba * 2048);
        iso[pvdOff] = 0x01;
        Encoding.ASCII.GetBytes("CD001").CopyTo(iso.AsSpan(pvdOff + 1));
        iso[pvdOff + 6] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(pvdOff + 158), rootLba);
        BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(pvdOff + 166), 2048);

        byte[] cnfText = Encoding.ASCII.GetBytes("BOOT = cdrom:\\SLUS_001.23;1\r\n");
        cnfText.CopyTo(iso.AsSpan((int)(cnfLba * 2048)));

        int exeOff = (int)(exeLba * 2048);
        Encoding.ASCII.GetBytes("PS-X EXE").CopyTo(iso.AsSpan(exeOff));
        BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(exeOff + 0x1C), (uint)psxTextSize);

        int rOff = (int)(rootLba * 2048);
        rOff += WriteIsoDirRecord(iso.AsSpan(rOff), "SYSTEM.CNF;1", cnfLba, (uint)cnfText.Length);
        WriteIsoDirRecord(iso.AsSpan(rOff), "SLUS_001.23;1", exeLba, (uint)exeFileBytes);
        return iso;
    }

    private static int WriteIsoDirRecord(Span<byte> dst, string name, uint lba, uint size)
    {
        int recLen = 33 + name.Length + ((33 + name.Length) % 2);
        dst[0] = (byte)recLen;
        BinaryPrimitives.WriteUInt32LittleEndian(dst[2..], lba);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[10..], size);
        dst[25] = 0;
        dst[32] = (byte)name.Length;
        Encoding.ASCII.GetBytes(name).CopyTo(dst[33..]);
        return recLen;
    }

    private static byte[] BuildSyntheticN64V64(int codeBytes, int totalBytes)
    {
        byte[] rom = new byte[totalBytes];
        // .z64 big-endian header, then swap to .v64
        rom[0] = 0x80; rom[1] = 0x37; rom[2] = 0x12; rom[3] = 0x40;
        FillSyntheticMipsWords(rom.AsSpan(0x1000, codeBytes), bigEndian: true);
        ConvertN64BlockToBigEndian(rom, swapMode: 1); // z64 <-> v64 pair swap is symmetric
        return rom;
    }

    private static void FillSyntheticMipsWords(Span<byte> dst, bool bigEndian)
    {
        uint[] pattern =
        [
            0x27BDFFE0u, // addiu $sp, $sp, -32
            0xAFBF001Cu, // sw $ra, 28($sp)
            0x0C001000u, // jal 0x4000
            0x00000000u, // nop
            0x8FBF001Cu, // lw $ra, 28($sp)
            0x03E00008u, // jr $ra
            0x27BD0020u, // addiu $sp, $sp, 32
            0x24020001u  // addiu $v0, $zero, 1
        ];
        for (int off = 0, idx = 0; off + 3 < dst.Length; off += 4, idx++)
        {
            uint w = pattern[idx % pattern.Length];
            if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(dst[off..], w);
            else BinaryPrimitives.WriteUInt32LittleEndian(dst[off..], w);
        }
    }
}
