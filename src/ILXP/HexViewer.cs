using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ILXP
{
    /// <summary>Kind of structure a byte range belongs to.</summary>
    internal enum HexRegionKind
    {
        None,
        DosHeader,
        PeSignature,
        CoffHeader,
        OptionalHeader,
        SectionTable,
        SectionData,
        ClrHeader,
        MetadataRoot,
        StreamHeader,
        StringHeap,
        UserStringHeap,
        BlobHeap,
        GuidHeap,
        TableHeap,
        Resource,
        EntryPoint,
        CustomData
    }

    /// <summary>One structure (or annotated gap) inside a file.</summary>
    internal sealed class HexRegion
    {
        /// <summary>File offset where the region starts.</summary>
        public long Start;

        /// <summary>Number of bytes the region covers (0 for an end-of-file marker).</summary>
        public long Length;

        /// <summary>Structure the region represents.</summary>
        public HexRegionKind Kind;

        /// <summary>Short human name, for example ".text section" or "#Strings heap".</summary>
        public string Label;

        /// <summary>Extra text for the tooltip and the details pane.</summary>
        public string Detail;

        /// <summary>Offset one past the last byte of the region.</summary>
        public long End
        {
            get { return Start + Length; }
        }

        /// <summary>True when the offset falls inside the region.</summary>
        public bool Contains(long offset)
        {
            return Length > 0 && offset >= Start && offset < End;
        }

        /// <summary>Compact text form used by the CLI and the region list.</summary>
        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture, "0x{0:X8}  0x{1:X8}  {2,-14}  {3}",
                Start, Length, Kind, Label);
        }
    }

    /// <summary>
    /// A file opened for hex viewing together with a defensive map of its PE, CLR and
    /// metadata structures. Parsing never throws: damaged or truncated files simply produce
    /// fewer regions plus a CustomData note that explains what could not be read.
    /// </summary>
    internal sealed class HexDocument
    {
        private const int DefaultBytesPerRow = 16;
        private const int MaximumLoad = int.MaxValue - 64;

        private static readonly int[] ResolutionScopeTables = new int[] { 0x00, 0x1A, 0x23, 0x01 };
        private static readonly int[] TypeDefOrRefTables = new int[] { 0x02, 0x01, 0x1B };

        private readonly List<string> notes = new List<string>();
        private readonly List<string> issues = new List<string>();

        private string loadNote;
        private PeInspector.PeInfo pe;
        private int[] tableRows;
        private int tableStreamStart = -1;
        private int heapSizes;
        private bool hasTables;
        private bool hasUnrecognisedRegion;

        private HexDocument()
        {
            Bytes = new byte[0];
            Regions = new List<HexRegion>();
            BytesPerRow = DefaultBytesPerRow;
        }

        /// <summary>Raw file bytes. May be shorter than the file when reading failed.</summary>
        public byte[] Bytes;

        /// <summary>Detected structures, sorted by start offset.</summary>
        public List<HexRegion> Regions;

        /// <summary>Bytes per row of the hex dump (default 16).</summary>
        public int BytesPerRow { get; set; }

        /// <summary>Path the document was opened from, or null for an in-memory buffer.</summary>
        public string SourcePath { get; private set; }

        /// <summary>Why the file could not be read completely, or null.</summary>
        public string LoadNote
        {
            get { return loadNote; }
        }

        /// <summary>Problems found while parsing; always empty for a healthy PE image.</summary>
        public IList<string> Notes
        {
            get { return notes.AsReadOnly(); }
        }

        /// <summary>True when the buffer starts with the MZ signature.</summary>
        public bool HasDosHeader
        {
            get { return Bytes.Length >= 2 && Bytes[0] == (byte)'M' && Bytes[1] == (byte)'Z'; }
        }

        /// <summary>Opens a file, reading as much as possible. Never throws.</summary>
        public static HexDocument Open(string path)
        {
            HexDocument document = new HexDocument();
            document.SourcePath = path;

            if (string.IsNullOrEmpty(path))
            {
                document.loadNote = "no file was specified";
                document.ParsePeStructure();
                return document;
            }

            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long length = stream.Length;
                    int capacity = length > MaximumLoad ? MaximumLoad : (int)length;
                    byte[] buffer = new byte[capacity];
                    int read = 0;
                    while (read < capacity)
                    {
                        int chunk = stream.Read(buffer, read, capacity - read);
                        if (chunk <= 0)
                        {
                            break;
                        }
                        read += chunk;
                    }

                    if (read != capacity)
                    {
                        Array.Resize(ref buffer, read);
                        document.loadNote = "the file ended after " + read + " of " + capacity + " bytes";
                    }
                    else if (length > MaximumLoad)
                    {
                        document.loadNote = "only the first " + MaximumLoad + " bytes were loaded";
                    }

                    document.Bytes = buffer;
                }
            }
            catch (Exception ex)
            {
                document.Bytes = new byte[0];
                document.loadNote = "the file could not be read: " + ex.Message;
            }

            document.ParsePeStructure();
            return document;
        }

        /// <summary>Creates a document over an existing buffer (the buffer is not copied).</summary>
        public static HexDocument FromBytes(byte[] bytes)
        {
            HexDocument document = new HexDocument();
            document.Bytes = bytes ?? new byte[0];
            document.ParsePeStructure();
            return document;
        }

        /// <summary>Maps an RVA to a file offset, or returns -1 when it is not mapped.</summary>
        public long RvaToFileOffset(uint rva)
        {
            if (pe == null || !pe.IsValid)
            {
                return -1;
            }

            int offset = PeInspector.RvaToOffset(pe, rva);
            if (offset < 0 || offset >= Bytes.Length)
            {
                return -1;
            }
            return offset;
        }

        /// <summary>Formats one row of the dump, for example "000001A0  4D 5A ...  |MZ..|".</summary>
        public string FormatRow(long offset)
        {
            int rowBytes = BytesPerRow > 0 ? BytesPerRow : DefaultBytesPerRow;
            StringBuilder text = new StringBuilder(rowBytes * 4 + 32);

            text.Append(offset.ToString("X8", CultureInfo.InvariantCulture));
            text.Append("  ");

            for (int i = 0; i < rowBytes; i++)
            {
                long index = offset + i;
                if (index >= 0 && index < Bytes.Length)
                {
                    text.Append(Bytes[index].ToString("X2", CultureInfo.InvariantCulture));
                    text.Append(' ');
                }
                else
                {
                    text.Append("   ");
                }
            }

            text.Append(" |");
            for (int i = 0; i < rowBytes; i++)
            {
                long index = offset + i;
                if (index >= 0 && index < Bytes.Length)
                {
                    byte value = Bytes[index];
                    text.Append(value >= 0x20 && value < 0x7F ? (char)value : '.');
                }
                else
                {
                    text.Append(' ');
                }
            }
            text.Append('|');

            return text.ToString();
        }

        /// <summary>Formats a byte range as several aligned rows.</summary>
        public string FormatRange(long offset, int length)
        {
            int rowBytes = BytesPerRow > 0 ? BytesPerRow : DefaultBytesPerRow;
            if (offset < 0)
            {
                offset = 0;
            }
            if (length < 0)
            {
                length = 0;
            }

            // Rows are aligned down to the row size so the dump always looks like a dump.
            long start = offset - (offset % rowBytes);
            long end = offset + length;

            StringBuilder text = new StringBuilder();
            for (long position = start; position < end; position += rowBytes)
            {
                text.AppendLine(FormatRow(position));
            }
            return text.ToString();
        }

        /// <summary>
        /// The most specific region containing the offset (smallest range wins, so a heap
        /// beats the metadata root that contains it), or null when nothing is known.
        /// </summary>
        public HexRegion RegionAt(long offset)
        {
            HexRegion best = null;
            for (int i = 0; i < Regions.Count; i++)
            {
                HexRegion region = Regions[i];
                if (!region.Contains(offset))
                {
                    continue;
                }
                if (best == null || region.Length < best.Length)
                {
                    best = region;
                }
            }
            return best;
        }

        /// <summary>Human description of the byte at the offset.</summary>
        public string Describe(long offset)
        {
            if (Bytes == null || offset < 0 || offset >= Bytes.Length)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "offset 0x{0:X} is outside the file (size {1} bytes)", offset, Bytes == null ? 0 : Bytes.Length);
            }

            HexRegion region = RegionAt(offset);
            if (region == null)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "offset 0x{0:X} is not covered by any known structure", offset);
            }

            long delta = offset - region.Start;
            if (delta == 0)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "offset 0x{0:X} is the start of {1}", offset, region.Label);
            }

            return string.Format(CultureInfo.InvariantCulture,
                "offset 0x{0:X} is inside {1} (+0x{2:X})", offset, region.Label, delta);
        }

        /// <summary>Finds the next occurrence of a byte pattern at or after the offset.</summary>
        public long FindNext(byte[] pattern, long startOffset)
        {
            if (pattern == null || pattern.Length == 0 || Bytes == null)
            {
                return -1;
            }
            if (startOffset < 0)
            {
                startOffset = 0;
            }

            long last = Bytes.Length - pattern.Length;
            for (long position = startOffset; position <= last; position++)
            {
                int matched = 0;
                while (matched < pattern.Length && Bytes[position + matched] == pattern[matched])
                {
                    matched++;
                }
                if (matched == pattern.Length)
                {
                    return position;
                }
            }
            return -1;
        }

        /// <summary>
        /// Parses a search pattern: "4D 5A" and "4D5A" are read as hex bytes, anything else
        /// (for example "MZ" or "BSJB") is read as ASCII text.
        /// </summary>
        public static byte[] ParsePattern(string text)
        {
            if (text == null)
            {
                return null;
            }

            string trimmed = text.Trim();
            if (trimmed.Length == 0)
            {
                return null;
            }

            string[] tokens = trimmed.Split(new char[] { ' ', ',', ';', '-' }, StringSplitOptions.RemoveEmptyEntries);
            bool allHex = tokens.Length > 0;
            for (int i = 0; i < tokens.Length && allHex; i++)
            {
                allHex = tokens[i].Length >= 1 && tokens[i].Length <= 2 && IsHexToken(tokens[i]);
            }
            if (allHex)
            {
                byte[] bytes = new byte[tokens.Length];
                for (int i = 0; i < tokens.Length; i++)
                {
                    bytes[i] = byte.Parse(tokens[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                }
                return bytes;
            }

            if (trimmed.Length >= 2 && trimmed.Length % 2 == 0 && IsHexToken(trimmed))
            {
                byte[] bytes = new byte[trimmed.Length / 2];
                for (int i = 0; i < bytes.Length; i++)
                {
                    bytes[i] = byte.Parse(trimmed.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                }
                return bytes;
            }

            return Encoding.UTF8.GetBytes(trimmed);
        }

        private static bool IsHexToken(string token)
        {
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                bool digit = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!digit)
                {
                    return false;
                }
            }
            return token.Length > 0;
        }

        /// <summary>
        /// Walks the PE, CLR and metadata headers and fills <see cref="Regions"/>. Every read is
        /// bounds-checked; a damaged file yields partial regions plus a CustomData note.
        /// </summary>
        public void ParsePeStructure()
        {
            Regions.Clear();
            notes.Clear();
            issues.Clear();
            tableRows = null;
            tableStreamStart = -1;
            heapSizes = 0;
            hasTables = false;
            hasUnrecognisedRegion = false;
            pe = null;

            if (Bytes == null)
            {
                Bytes = new byte[0];
            }
            byte[] data = Bytes;

            if (!string.IsNullOrEmpty(loadNote))
            {
                issues.Add(loadNote);
            }

            try
            {
                if (data.Length > 0)
                {
                    pe = PeInspector.Inspect(data);
                }
            }
            catch (Exception ex)
            {
                issues.Add("PE inspection failed: " + ex.Message);
            }

            int peOffset = -1;
            if (data.Length >= 0x40)
            {
                peOffset = BitConverter.ToInt32(data, 0x3C);
            }
            bool hasMz = data.Length >= 2 && data[0] == (byte)'M' && data[1] == (byte)'Z';

            if (hasMz)
            {
                AddRegion(0, Math.Min(0x40, data.Length), HexRegionKind.DosHeader, "DOS header",
                    "MZ signature, e_lfanew = " + HexValue(peOffset) +
                    (peOffset >= 0 && peOffset < data.Length ? " (inside the file)" : " (outside the file)"));

                if (peOffset > 0x40 && peOffset < data.Length)
                {
                    AddRegion(0x40, peOffset - 0x40, HexRegionKind.CustomData, "DOS stub",
                        "code or data between the DOS header and the PE header");
                }
            }

            if (pe != null && pe.IsValid)
            {
                ParseValidPe(data, pe);
            }
            else
            {
                ParseHeaderFallback(data, peOffset, hasMz);
                if (pe != null)
                {
                    issues.Add(pe.Error ?? "the PE headers are not valid");
                }
                else
                {
                    issues.Add("the file could not be inspected as a PE image");
                }
            }

            if (Regions.Count == 0)
            {
                string detail = "no known structure was found in this file";
                if (issues.Count > 0)
                {
                    detail = detail + ": " + JoinIssues();
                }
                AddRegion(0, data.Length, HexRegionKind.CustomData, "Unrecognised data", detail);
                hasUnrecognisedRegion = true;
            }

            AddParseNote(data);
            SortRegions();

            for (int i = 0; i < issues.Count; i++)
            {
                notes.Add(issues[i]);
            }
        }

        private void ParseValidPe(byte[] data, PeInspector.PeInfo info)
        {
            int peOffset = info.PeOffset;
            if (peOffset >= 0 && peOffset + 4 <= data.Length &&
                data[peOffset] == (byte)'P' && data[peOffset + 1] == (byte)'E')
            {
                AddRegion(peOffset, 4, HexRegionKind.PeSignature, "PE signature",
                    "PE\\0\\0 at offset " + HexValue(peOffset));
            }
            else
            {
                issues.Add("the PE signature is missing");
            }

            int coffOffset = peOffset + 4;
            if (coffOffset >= 0 && coffOffset + 20 <= data.Length)
            {
                AddRegion(coffOffset, 20, HexRegionKind.CoffHeader, "COFF header",
                    string.Format(CultureInfo.InvariantCulture,
                        "{0}, {1} section(s), timestamp 0x{2:X8}, characteristics 0x{3:X4}",
                        info.Machine, info.Sections.Count, info.Timestamp, info.Characteristics));
            }
            else
            {
                issues.Add("the COFF header is truncated");
            }

            int optionalOffset = info.OptionalHeaderOffset;
            ushort magic = 0;
            bool magicRead = TryReadU16(data, optionalOffset, out magic);
            if (magicRead && info.OptionalHeaderSize >= 2)
            {
                long declared = info.OptionalHeaderSize;
                long length = ClampLength(optionalOffset, declared);
                if (length < declared)
                {
                    issues.Add("the optional header is truncated");
                }
                AddRegion(optionalOffset, length, HexRegionKind.OptionalHeader,
                    magic == 0x20B ? "Optional header (PE32+)" : "Optional header (PE32)",
                    string.Format(CultureInfo.InvariantCulture,
                        "magic 0x{0:X4}, image base 0x{1:X}, entry point RVA 0x{2:X}, subsystem {3}",
                        magic, info.ImageBase, info.EntryPoint, info.Subsystem));
            }
            else
            {
                issues.Add("the optional header is missing or truncated");
            }

            int tableOffset = info.SectionTableOffset;
            long tableLength = (long)info.Sections.Count * 40;
            if (tableOffset > 0 && tableOffset < data.Length && info.Sections.Count > 0)
            {
                long length = ClampLength(tableOffset, tableLength);
                if (length < tableLength)
                {
                    issues.Add("the section table is truncated");
                }
                AddRegion(tableOffset, length, HexRegionKind.SectionTable, "Section table",
                    info.Sections.Count + " entries, 40 bytes each");
            }

            for (int i = 0; i < info.Sections.Count; i++)
            {
                PeSection section = info.Sections[i];
                long start = section.RawOffset;
                long declared = section.RawSize;
                if (declared <= 0 || start < 0 || start >= data.Length)
                {
                    continue;
                }

                long length = ClampLength(start, declared);
                string name = CleanName(section.Name);
                string label = (name.Length == 0 ? "(unnamed)" : name) + " section";
                string detail = string.Format(CultureInfo.InvariantCulture,
                    "RVA 0x{0:X8}, virtual size 0x{1:X}, raw offset 0x{2:X8}, raw size 0x{3:X} ({4}{5})",
                    section.VirtualAddress, section.VirtualSize, section.RawOffset, section.RawSize,
                    section.IsExecutable ? "X" : "-", section.IsWritable ? "W" : "-");
                if (length < declared)
                {
                    detail = detail + ", truncated: only " + length + " bytes present";
                    issues.Add("section " + label + " is truncated");
                }
                AddRegion(start, length, HexRegionKind.SectionData, label, detail);
            }

            ParseClrHeader(data, info);
            ParseEntryPoint(data, info);
        }

        private void ParseHeaderFallback(byte[] data, int peOffset, bool hasMz)
        {
            if (!hasMz)
            {
                issues.Add("the file does not start with the MZ signature");
                return;
            }
            if (peOffset <= 0 || peOffset >= data.Length)
            {
                issues.Add("e_lfanew points outside the file");
                return;
            }
            if (peOffset + 4 > data.Length ||
                data[peOffset] != (byte)'P' || data[peOffset + 1] != (byte)'E' ||
                data[peOffset + 2] != 0 || data[peOffset + 3] != 0)
            {
                issues.Add("no PE signature at e_lfanew");
                return;
            }

            AddRegion(peOffset, 4, HexRegionKind.PeSignature, "PE signature",
                "PE\\0\\0 (best effort: the rest of the headers is damaged)");

            if (peOffset + 24 > data.Length)
            {
                issues.Add("the COFF header is truncated");
                return;
            }

            ushort sectionCount = (ushort)(data[peOffset + 6] | (data[peOffset + 7] << 8));
            AddRegion(peOffset + 4, 20, HexRegionKind.CoffHeader, "COFF header",
                "machine 0x" + ((ushort)(data[peOffset + 4] | (data[peOffset + 5] << 8))).ToString("X4", CultureInfo.InvariantCulture) +
                ", " + sectionCount + " declared section(s) (best effort)");

            ushort optionalSize = (ushort)(data[peOffset + 20] | (data[peOffset + 21] << 8));
            int optionalOffset = peOffset + 24;
            ushort magic = 0;
            if (optionalSize >= 2 && TryReadU16(data, optionalOffset, out magic))
            {
                long length = ClampLength(optionalOffset, optionalSize);
                if (length < optionalSize)
                {
                    issues.Add("the optional header is truncated");
                }
                AddRegion(optionalOffset, length, HexRegionKind.OptionalHeader,
                    magic == 0x20B ? "Optional header (PE32+)" : "Optional header (PE32)",
                    "best effort, magic 0x" + magic.ToString("X4", CultureInfo.InvariantCulture));
            }
            else
            {
                issues.Add("the optional header is missing or truncated");
            }

            int tableOffset = optionalOffset + optionalSize;
            long tableLength = (long)sectionCount * 40;
            if (sectionCount > 0 && tableOffset > 0 && tableOffset < data.Length)
            {
                long length = ClampLength(tableOffset, tableLength);
                if (length < tableLength)
                {
                    issues.Add("the section table is truncated");
                }
                AddRegion(tableOffset, length, HexRegionKind.SectionTable, "Section table",
                    sectionCount + " declared entries, 40 bytes each (best effort)");
            }
        }

        private void ParseClrHeader(byte[] data, PeInspector.PeInfo info)
        {
            int offset = info.ClrHeaderOffset;
            if (offset <= 0 || offset + 20 > data.Length)
            {
                issues.Add("no readable CLR header (the file may be native)");
                return;
            }

            uint declaredSize = 0;
            TryReadU32(data, offset, out declaredSize);
            long declared = declaredSize >= 20 && declaredSize <= 0x1000 ? declaredSize : 72;
            long length = ClampLength(offset, declared);
            if (length < declared)
            {
                issues.Add("the CLR header is truncated");
            }

            string flags = string.Empty;
            if ((info.CorFlags & 0x1) != 0)
            {
                flags += " ILONLY";
            }
            if ((info.CorFlags & 0x2) != 0)
            {
                flags += " 32BITREQUIRED";
            }
            if ((info.CorFlags & 0x20000) != 0)
            {
                flags += " 32BITPREFERRED";
            }

            AddRegion(offset, length, HexRegionKind.ClrHeader, "CLR header",
                string.Format(CultureInfo.InvariantCulture,
                    "IMAGE_COR20_HEADER, CLR {0}, flags 0x{1:X8}{2}, metadata RVA 0x{3:X}, resources RVA 0x{4:X}, entry point token 0x{5:X8}",
                    string.IsNullOrEmpty(info.ClrVersion) ? "?" : info.ClrVersion,
                    info.CorFlags, flags, info.MetadataRva, info.ResourcesRva, info.EntryPointToken));

            ParseMetadata(data, info);
            ParseResources(data, info);
        }

        private void ParseMetadata(byte[] data, PeInspector.PeInfo info)
        {
            if (info.MetadataRva == 0)
            {
                issues.Add("the CLR header has no metadata directory");
                return;
            }

            int root = PeInspector.RvaToOffset(info, info.MetadataRva);
            if (root < 0 || root + 16 > data.Length)
            {
                issues.Add("the metadata root is outside the file");
                return;
            }

            uint signature = 0;
            TryReadU32(data, root, out signature);
            long declared = info.MetadataSize;
            long length = ClampLength(root, declared);
            if (length < declared)
            {
                issues.Add("the metadata root is truncated");
            }

            AddRegion(root, length, HexRegionKind.MetadataRoot, "Metadata root",
                string.Format(CultureInfo.InvariantCulture,
                    "signature 0x{0:X8}{1}, metadata size 0x{2:X}",
                    signature, signature == 0x424A5342 ? " (BSJB)" : " (not BSJB)", declared));

            if (signature != 0x424A5342)
            {
                issues.Add("the metadata root signature is not BSJB");
                return;
            }

            uint versionLength = 0;
            if (!TryReadU32(data, root + 12, out versionLength) || versionLength > 255)
            {
                issues.Add("the metadata version string is invalid");
                return;
            }

            string version = string.Empty;
            int versionStart = root + 16;
            if (versionLength > 0 && versionStart + (long)versionLength <= data.Length)
            {
                version = Encoding.ASCII.GetString(data, versionStart, (int)versionLength).TrimEnd('\0');
            }
            else if (versionLength > 0)
            {
                issues.Add("the metadata version string is truncated");
            }

            long cursor = versionStart + (((long)versionLength + 3) & ~3L);
            ushort flags = 0;
            ushort streamCount = 0;
            if (!TryReadU16(data, cursor, out flags) || !TryReadU16(data, cursor + 2, out streamCount))
            {
                issues.Add("the metadata stream header is truncated");
                return;
            }
            cursor += 4;

            if (streamCount > 32)
            {
                issues.Add("implausible stream count " + streamCount + ", stopping");
                streamCount = 32;
            }

            for (int i = 0; i < streamCount; i++)
            {
                uint streamOffset = 0;
                uint streamSize = 0;
                if (!TryReadU32(data, cursor, out streamOffset) || !TryReadU32(data, cursor + 4, out streamSize))
                {
                    issues.Add("a metadata stream header is truncated");
                    break;
                }

                int nameStart = (int)(cursor + 8);
                int nameLength = 0;
                while (nameStart + nameLength < data.Length && nameLength < 32 && data[nameStart + nameLength] != 0)
                {
                    nameLength++;
                }
                string name = nameLength > 0 ? Encoding.ASCII.GetString(data, nameStart, nameLength) : "(unnamed)";
                int headerLength = 8 + ((nameLength + 1 + 3) & ~3);

                AddRegion(cursor, Math.Min(headerLength, data.Length - cursor), HexRegionKind.StreamHeader,
                    "Stream header " + name,
                    string.Format(CultureInfo.InvariantCulture, "offset 0x{0:X} (file 0x{1:X}), size 0x{2:X}",
                        streamOffset, root + (long)streamOffset, streamSize));

                cursor += headerLength;

                long streamStart = root + (long)streamOffset;
                long streamLength = ClampLength(streamStart, streamSize);
                if (streamLength < streamSize)
                {
                    issues.Add(name + " stream is truncated");
                }

                HexRegionKind kind = HexRegionKind.CustomData;
                string label = "stream " + name;
                if (name == "#~" || name == "#-")
                {
                    kind = HexRegionKind.TableHeap;
                    label = name + " tables";
                }
                else if (name == "#Strings")
                {
                    kind = HexRegionKind.StringHeap;
                    label = "#Strings heap";
                }
                else if (name == "#US")
                {
                    kind = HexRegionKind.UserStringHeap;
                    label = "#US heap";
                }
                else if (name == "#Blob")
                {
                    kind = HexRegionKind.BlobHeap;
                    label = "#Blob heap";
                }
                else if (name == "#GUID")
                {
                    kind = HexRegionKind.GuidHeap;
                    label = "#GUID heap";
                }

                string detail = string.Format(CultureInfo.InvariantCulture,
                    "0x{0:X} bytes at file offset 0x{1:X}", streamSize, streamStart);
                if (kind == HexRegionKind.TableHeap && streamStart >= 0 && streamStart < data.Length)
                {
                    detail = detail + ", " + ParseTableStream(data, (int)streamStart, streamLength);
                }

                AddRegion(streamStart, streamLength, kind, label, detail);
            }

            if (version.Length > 0)
            {
                // The version string is worth keeping even when it is not a region of its own.
                notes.Add("metadata version " + version + ", " + streamCount + " stream(s)");
            }
        }

        private string ParseTableStream(byte[] data, int start, long length)
        {
            if (length < 24 || start + 24 > data.Length)
            {
                issues.Add("the metadata table stream is too small");
                return "unreadable";
            }

            heapSizes = data[start + 6];
            ulong valid = 0;
            for (int i = 0; i < 8; i++)
            {
                valid |= (ulong)data[start + 8 + i] << (8 * i);
            }

            long cursor = start + 24;
            tableRows = new int[64];
            int tables = 0;
            long rows = 0;
            for (int i = 0; i < 64; i++)
            {
                if ((valid & (1UL << i)) == 0)
                {
                    continue;
                }
                if (cursor + 4 > start + length)
                {
                    issues.Add("the table row counts are truncated");
                    tableRows = null;
                    return "truncated row counts";
                }
                uint count = 0;
                TryReadU32(data, cursor, out count);
                cursor += 4;
                tableRows[i] = count > int.MaxValue ? int.MaxValue : (int)count;
                tables++;
                rows += count;
            }

            tableStreamStart = (int)cursor;
            hasTables = true;
            return tables + " table(s), " + rows + " row(s)";
        }

        private void ParseResources(byte[] data, PeInspector.PeInfo info)
        {
            if (info.ResourcesRva == 0 || info.ResourcesSize == 0)
            {
                return;
            }

            int offset = PeInspector.RvaToOffset(info, info.ResourcesRva);
            if (offset < 0 || offset >= data.Length)
            {
                issues.Add("the managed resource directory is outside the file");
                return;
            }

            long declared = info.ResourcesSize;
            long length = ClampLength(offset, declared);
            if (length < declared)
            {
                issues.Add("the managed resource directory is truncated");
            }
            AddRegion(offset, length, HexRegionKind.Resource, "Managed resources",
                string.Format(CultureInfo.InvariantCulture, "RVA 0x{0:X}, {1} bytes", info.ResourcesRva, declared));
        }

        private void ParseEntryPoint(byte[] data, PeInspector.PeInfo info)
        {
            long offset = -1;
            string detail = null;

            if (info.IsManaged && info.EntryPointToken != 0)
            {
                offset = FindMethodBody(data, info, info.EntryPointToken);
                if (offset >= 0)
                {
                    detail = "managed entry point token 0x" + info.EntryPointToken.ToString("X8", CultureInfo.InvariantCulture);
                }
            }

            if (offset < 0 && info.EntryPoint != 0)
            {
                int mapped = PeInspector.RvaToOffset(info, info.EntryPoint);
                if (mapped >= 0 && mapped < data.Length)
                {
                    offset = mapped;
                    detail = "native entry point RVA 0x" + info.EntryPoint.ToString("X", CultureInfo.InvariantCulture);
                }
            }

            if (offset < 0)
            {
                // A DLL has no entry point; that is normal, not a problem.
                if ((info.Characteristics & 0x2000) == 0)
                {
                    issues.Add("the entry point could not be mapped to a file offset");
                }
                return;
            }

            AddRegion(offset, Math.Min(16, data.Length - offset), HexRegionKind.EntryPoint, "Entry point", detail);
        }

        private long FindMethodBody(byte[] data, PeInspector.PeInfo info, uint token)
        {
            if (!hasTables || tableRows == null || tableStreamStart < 0)
            {
                return -1;
            }
            if ((token >> 24) != 0x06)
            {
                return -1;
            }

            int row = (int)(token & 0xFFFFFF);
            if (row <= 0 || row > tableRows[6])
            {
                return -1;
            }

            // MethodDef rows are not the first table: skip every table that precedes it.
            long rowOffset = tableStreamStart;
            for (int table = 0; table < 0x06; table++)
            {
                if (tableRows[table] > 0)
                {
                    rowOffset += (long)RowSize(table) * tableRows[table];
                }
            }
            rowOffset += (long)RowSize(0x06) * (row - 1);

            uint rva = 0;
            if (!TryReadU32(data, rowOffset, out rva))
            {
                return -1;
            }

            int offset = PeInspector.RvaToOffset(info, rva);
            if (offset < 0 || offset >= data.Length)
            {
                return -1;
            }
            return offset;
        }

        private int IndexSize(int table)
        {
            return tableRows != null && table >= 0 && table < tableRows.Length && tableRows[table] > 0xFFFF ? 4 : 2;
        }

        private int CodedIndexSize(int[] tables, int tagBits)
        {
            int maximum = 0;
            for (int i = 0; i < tables.Length; i++)
            {
                int count = tableRows[tables[i]];
                if (count > maximum)
                {
                    maximum = count;
                }
            }
            return maximum < (1 << (16 - tagBits)) ? 2 : 4;
        }

        /// <summary>Row size of the metadata tables needed to locate a MethodDef row.</summary>
        private int RowSize(int table)
        {
            int stringSize = (heapSizes & 0x01) != 0 ? 4 : 2;
            int guidSize = (heapSizes & 0x02) != 0 ? 4 : 2;
            int blobSize = (heapSizes & 0x04) != 0 ? 4 : 2;

            switch (table)
            {
                case 0x00: // Module
                    return 2 + stringSize + guidSize * 3;
                case 0x01: // TypeRef
                    return CodedIndexSize(ResolutionScopeTables, 2) + stringSize * 2;
                case 0x02: // TypeDef
                    return 4 + stringSize * 2 + CodedIndexSize(TypeDefOrRefTables, 2) +
                           IndexSize(0x04) + IndexSize(0x06);
                case 0x03: // FieldPtr
                    return IndexSize(0x04);
                case 0x04: // Field
                    return 2 + stringSize + blobSize;
                case 0x05: // MethodPtr
                    return IndexSize(0x06);
                case 0x06: // MethodDef
                    return 4 + 2 + 2 + stringSize + blobSize + IndexSize(0x08);
                default:
                    return 0;
            }
        }

        private void AddParseNote(byte[] data)
        {
            if (issues.Count == 0 || hasUnrecognisedRegion)
            {
                return;
            }

            // A zero-length marker at the end of the file: the note describes the parse, it
            // does not claim any bytes that a real structure already owns.
            Regions.Add(new HexRegion
            {
                Start = data.Length,
                Length = 0,
                Kind = HexRegionKind.CustomData,
                Label = "Parse notes",
                Detail = JoinIssues()
            });
        }

        private string JoinIssues()
        {
            StringBuilder text = new StringBuilder();
            for (int i = 0; i < issues.Count; i++)
            {
                if (i > 0)
                {
                    text.Append("; ");
                }
                text.Append(issues[i]);
            }
            return text.ToString();
        }

        private void AddRegion(long start, long length, HexRegionKind kind, string label, string detail)
        {
            byte[] data = Bytes ?? new byte[0];
            if (start < 0)
            {
                start = 0;
            }
            if (start > data.Length)
            {
                return;
            }
            if (length < 0)
            {
                length = 0;
            }
            if (length > data.Length - start)
            {
                length = data.Length - start;
            }

            Regions.Add(new HexRegion
            {
                Start = start,
                Length = length,
                Kind = kind,
                Label = label,
                Detail = detail
            });
        }

        private long ClampLength(long start, long declared)
        {
            byte[] data = Bytes ?? new byte[0];
            if (start < 0 || start >= data.Length || declared <= 0)
            {
                return 0;
            }
            long available = data.Length - start;
            return declared < available ? declared : available;
        }

        private void SortRegions()
        {
            Regions.Sort(delegate(HexRegion left, HexRegion right)
            {
                int byStart = left.Start.CompareTo(right.Start);
                if (byStart != 0)
                {
                    return byStart;
                }
                return right.Length.CompareTo(left.Length);
            });
        }

        /// <summary>Compact region map (one line per region) for the CLI.</summary>
        public string FormatRegionMap()
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine("regions       : " + Regions.Count);
            for (int i = 0; i < Regions.Count; i++)
            {
                text.AppendLine("  " + Regions[i]);
            }
            return text.ToString();
        }

        /// <summary>Region list with details and parse notes, used by --pe-structure.</summary>
        public string FormatRegionDetails()
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine("file          : " + (SourcePath ?? "(memory)"));
            text.AppendLine("size          : " + (Bytes == null ? 0 : Bytes.Length) + " bytes");
            text.AppendLine("regions       : " + Regions.Count);
            text.AppendLine();
            text.AppendLine("  start       length      kind            label");

            for (int i = 0; i < Regions.Count; i++)
            {
                HexRegion region = Regions[i];
                text.AppendLine("  " + region);
                if (!string.IsNullOrEmpty(region.Detail))
                {
                    text.AppendLine("              " + region.Detail);
                }
            }

            if (notes.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("notes         :");
                for (int i = 0; i < notes.Count; i++)
                {
                    text.AppendLine("  ! " + notes[i]);
                }
            }
            return text.ToString();
        }

        private static string HexValue(int value)
        {
            return value < 0 ? "-" : "0x" + value.ToString("X", CultureInfo.InvariantCulture);
        }

        private static string CleanName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return string.Empty;
            }

            StringBuilder text = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                text.Append(c >= 0x20 && c < 0x7F ? c : '?');
            }
            return text.ToString();
        }

        private static bool TryReadU16(byte[] data, long offset, out ushort value)
        {
            value = 0;
            if (data == null || offset < 0 || offset + 2 > data.Length)
            {
                return false;
            }
            value = (ushort)(data[offset] | (data[offset + 1] << 8));
            return true;
        }

        private static bool TryReadU32(byte[] data, long offset, out uint value)
        {
            value = 0;
            if (data == null || offset < 0 || offset + 4 > data.Length)
            {
                return false;
            }
            value = (uint)(data[offset] |
                           (data[offset + 1] << 8) |
                           (data[offset + 2] << 16) |
                           (data[offset + 3] << 24));
            return true;
        }
    }
}
