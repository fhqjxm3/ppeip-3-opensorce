using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DocStamp.Core.Hwp5
{
    public enum CfbEntryType
    {
        Empty = 0,
        Storage = 1,
        Stream = 2,
        Root = 5,
    }

    public sealed class CfbEntry
    {
        public string Name { get; }
        public CfbEntryType Type { get; }
        public uint StartSector { get; }
        public long Size { get; }
        public int Index { get; }

        public CfbEntry(int index, string name, CfbEntryType type, uint startSector, long size)
        {
            Index = index;
            Name = name;
            Type = type;
            StartSector = startSector;
            Size = size;
        }
    }

        public sealed class CompoundFile
    {
        private const uint EndOfChain = 0xFFFFFFFE;
        private const uint FreeSector = 0xFFFFFFFF;
        private const uint NoStream = 0xFFFFFFFF;
        private const int HeaderSize = 512;

        private readonly byte[] _data;
        private readonly int _sectorSize;
        private readonly int _miniSectorSize;
        private readonly uint[] _fat;
        private readonly uint[] _miniFat;
        private readonly byte[] _miniStream;
        private readonly List<CfbEntry> _entries;

        public IReadOnlyList<CfbEntry> Entries
        {
            get { return _entries; }
        }

        private CompoundFile(byte[] data, int sectorSize, int miniSectorSize, uint[] fat, uint[] miniFat,
                             byte[] miniStream, List<CfbEntry> entries)
        {
            _data = data;
            _sectorSize = sectorSize;
            _miniSectorSize = miniSectorSize;
            _fat = fat;
            _miniFat = miniFat;
            _miniStream = miniStream;
            _entries = entries;
        }

        public static CompoundFile Open(string path)
        {
            return Parse(File.ReadAllBytes(path));
        }

        public static CompoundFile Parse(byte[] data)
        {
            if (data.Length < HeaderSize)
            {
                throw new InvalidDataException("CFB: 파일이 너무 작습니다.");
            }

            byte[] magic = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
            for (int i = 0; i < magic.Length; i++)
            {
                if (data[i] != magic[i])
                {
                    throw new InvalidDataException("CFB: 시그니처 불일치");
                }
            }

            int sectorShift = ReadU16(data, 30);
            int miniShift = ReadU16(data, 32);
            if (sectorShift < 7 || sectorShift > 16 || miniShift < 2 || miniShift > 12)
            {
                throw new InvalidDataException("CFB: 섹터 크기 헤더 오류");
            }

            int sectorSize = 1 << sectorShift;
            int miniSize = 1 << miniShift;
            uint numFat = ReadU32(data, 44);
            uint dirStart = ReadU32(data, 48);
            uint miniCutoff = ReadU32(data, 56);
            uint miniFatStart = ReadU32(data, 60);
            uint numMiniFat = ReadU32(data, 64);
            uint difatStart = ReadU32(data, 68);
            uint numDifat = ReadU32(data, 72);

            var difat = new List<uint>(109 + (int)numDifat);
            for (int i = 0; i < 109; i++)
            {
                uint v = ReadU32(data, 76 + i * 4);
                if (v < 0xFFFFFFFA)
                {
                    difat.Add(v);
                }
            }

            for (uint n = 0; n < numDifat; n++)
            {
                long off = HeaderSize + (long)difatStart * sectorSize;
                if (off + sectorSize > data.Length)
                {
                    break;
                }

                uint next = 0;
                for (int i = 0; i < sectorSize / 4; i++)
                {
                    uint v = ReadU32(data, (int)(off + i * 4));
                    if (i == sectorSize / 4 - 1)
                    {
                        next = v;
                    }
                    else if (v < 0xFFFFFFFA)
                    {
                        difat.Add(v);
                    }
                }

                difatStart = next;
                if (difatStart >= 0xFFFFFFFA)
                {
                    break;
                }
            }

            var fat = new List<uint>();
            foreach (uint fatSector in difat)
            {
                long off = HeaderSize + (long)fatSector * sectorSize;
                if (off + sectorSize > data.Length)
                {
                    continue;
                }

                for (int i = 0; i < sectorSize / 4; i++)
                {
                    fat.Add(ReadU32(data, (int)(off + i * 4)));
                }
            }

            uint[] fatArray = fat.ToArray();

            byte[] dirBytes = ReadChain(data, fatArray, sectorSize, dirStart);
            var entries = new List<CfbEntry>();
            for (int i = 0; i + 128 <= dirBytes.Length; i += 128)
            {
                int nameLen = ReadU16(dirBytes, i + 64);
                string name = string.Empty;
                if (nameLen >= 2 && nameLen <= 64)
                {
                    name = Encoding.Unicode.GetString(dirBytes, i, nameLen - 2);
                }

                byte typeByte = dirBytes[i + 66];
                uint start = ReadU32(dirBytes, i + 116);
                long size = ReadU32(dirBytes, i + 120);
                if (sectorSize == 4096)
                {
                    size |= (long)ReadU32(dirBytes, i + 124) << 32;
                }

                entries.Add(new CfbEntry(i / 128, name, (CfbEntryType)typeByte, start, size));
            }

            byte[] miniStream = Array.Empty<byte>();
            var root = entries.Find(e => e.Type == CfbEntryType.Root);
            if (root != null && root.StartSector < 0xFFFFFFFA)
            {
                miniStream = ReadChain(data, fatArray, sectorSize, root.StartSector);
            }

            var miniFat = new List<uint>();
            if (numMiniFat > 0 && miniFatStart < 0xFFFFFFFA)
            {
                byte[] mf = ReadChain(data, fatArray, sectorSize, miniFatStart);
                for (int i = 0; i + 4 <= mf.Length; i += 4)
                {
                    miniFat.Add(ReadU32(mf, i));
                }
            }

            return new CompoundFile(data, sectorSize, miniSize, fatArray, miniFat.ToArray(), miniStream, entries);
        }

        public CfbEntry? FindStream(string name)
        {
            foreach (CfbEntry e in _entries)
            {
                if (e.Type == CfbEntryType.Stream && string.Equals(e.Name, name, StringComparison.Ordinal))
                {
                    return e;
                }
            }

            return null;
        }

        public List<CfbEntry> FindSectionStreams()
        {
            var list = new List<CfbEntry>();
            foreach (CfbEntry e in _entries)
            {
                if (e.Type != CfbEntryType.Stream)
                {
                    continue;
                }

                if (e.Name.StartsWith("Section", StringComparison.Ordinal))
                {
                    string rest = e.Name.Substring(7);
                    int n;
                    if (rest.Length > 0 && int.TryParse(rest, System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture, out n))
                    {
                        list.Add(e);
                    }
                }
            }

            list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            return list;
        }

        public byte[] ReadStream(CfbEntry entry)
        {
            if (entry == null)
            {
                throw new ArgumentNullException(nameof(entry));
            }

            if (entry.Type != CfbEntryType.Stream)
            {
                throw new InvalidDataException("CFB: 스트림 엔트리가 아닙니다: " + entry.Name);
            }

            if (entry.Size == 0)
            {
                return Array.Empty<byte>();
            }

            if (entry.Size < 4096 && _miniStream.Length > 0)
            {
                var output = new List<byte>((int)entry.Size);
                uint sector = entry.StartSector;
                int guard = 0;
                while (sector < 0xFFFFFFFA && guard < 100000)
                {
                    long off = (long)sector * _miniSectorSize;
                    if (off >= _miniStream.Length)
                    {
                        break;
                    }

                    int take = (int)Math.Min(_miniSectorSize, _miniStream.Length - off);
                    for (int i = 0; i < take && output.Count < entry.Size; i++)
                    {
                        output.Add(_miniStream[off + i]);
                    }

                    if (sector >= _miniFat.Length)
                    {
                        break;
                    }

                    sector = _miniFat[sector];
                    guard++;
                }

                return output.ToArray();
            }

            byte[] raw = ReadChain(_data, _fat, _sectorSize, entry.StartSector);
            if (raw.Length > entry.Size)
            {
                var trimmed = new byte[entry.Size];
                Array.Copy(raw, trimmed, (int)entry.Size);
                return trimmed;
            }

            return raw;
        }

        public bool TryReadStream(string name, out byte[] data)
        {
            data = Array.Empty<byte>();
            CfbEntry? e = FindStream(name);
            if (e == null)
            {
                return false;
            }

            data = ReadStream(e);
            return true;
        }

        private static byte[] ReadChain(byte[] data, uint[] fat, int sectorSize, uint start)
        {
            if (start >= 0xFFFFFFFA || fat.Length == 0)
            {
                return Array.Empty<byte>();
            }

            int capacity = Math.Max(sectorSize, (int)Math.Min(data.Length, 1 << 20));
            var output = new MemoryStream(capacity);
            uint sector = start;
            int guard = 0;
            while (sector < 0xFFFFFFFA && guard < 200000)
            {
                long off = HeaderSize + (long)sector * sectorSize;
                if (off >= data.Length)
                {
                    break;
                }

                int take = (int)Math.Min(sectorSize, data.Length - off);
                output.Write(data, (int)off, take);
                if (sector >= fat.Length)
                {
                    break;
                }

                uint next = fat[sector];
                if (next == FreeSector)
                {
                    break;
                }

                sector = next;
                guard++;
            }

            return output.ToArray();
        }

        private static ushort ReadU16(byte[] b, int off)
        {
            return (ushort)(b[off] | (b[off + 1] << 8));
        }

        private static uint ReadU32(byte[] b, int off)
        {
            return (uint)(b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24));
        }
    }
}