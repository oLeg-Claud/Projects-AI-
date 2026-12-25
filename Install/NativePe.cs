// Read the PE image directly. No LoadLibrary/GetProcAddress call is used:
 // the build host need not be capable of executing the optional variant.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

public static class ProvodkaPeInspector
{
    private sealed class Image
    {
        private readonly byte[] bytes;
        private readonly string path;
        private int sectionTable, sectionCount;
        private uint headersSize;

        public Image(string file) { path = file; bytes = File.ReadAllBytes(file); }
        private Exception Invalid(string reason) { return new InvalidDataException(path + ": " + reason); }
        private void Bounds(int offset, int count)
        {
            if (offset < 0 || count < 0 || (long)offset + count > bytes.Length)
                throw Invalid("Truncated or malformed PE");
        }
        private uint U32(int p) { Bounds(p, 4); return BitConverter.ToUInt32(bytes, p); }
        private ushort U16(int p) { Bounds(p, 2); return BitConverter.ToUInt16(bytes, p); }
        private int Rva(uint rva)
        {
            if (rva < headersSize) { Bounds((int)rva, 1); return (int)rva; }
            for (int i = 0; i < sectionCount; ++i)
            {
                int s = sectionTable + 40 * i;
                uint size = U32(s + 16), address = U32(s + 12), raw = U32(s + 20);
                if (rva >= address && (ulong)rva - address < size)
                {
                    ulong offset = raw + ((ulong)rva - address);
                    if (offset > int.MaxValue) throw Invalid("Invalid section offset");
                    Bounds((int)offset, 1);
                    return (int)offset;
                }
            }
            throw Invalid("Invalid PE data-directory RVA");
        }
        private string CString(uint rva)
        {
            int p = Rva(rva), end = p;
            while (end < bytes.Length && bytes[end] != 0 && end - p < 1024) ++end;
            if (end == bytes.Length || end - p == 1024 || end == p)
                throw Invalid("Invalid export name");
            return Encoding.ASCII.GetString(bytes, p, end - p);
        }
        public string[] Exports()
        {
            if (U16(0) != 0x5a4d) throw Invalid("Not a PE file");
            uint peOffset = U32(0x3c);
            if (peOffset > int.MaxValue) throw Invalid("Invalid PE offset");
            int pe = (int)peOffset;
            Bounds(pe, 24);
            if (U32(pe) != 0x00004550 || U16(pe + 4) != 0x8664)
                throw Invalid("Not AMD64 PE");
            sectionCount = U16(pe + 6);
            int optSize = U16(pe + 20), opt = pe + 24;
            if ((U16(pe + 22) & 0x2000) == 0 || optSize < 120 || U16(opt) != 0x20b)
                throw Invalid("Not an x64 PE32+ DLL");
            Bounds(opt, optSize);
            sectionTable = opt + optSize;
            Bounds(sectionTable, 40 * sectionCount);
            headersSize = U32(opt + 60);
            if (U32(opt + 108) < 1u) throw Invalid("No PE export directory");
            uint exportRva = U32(opt + 112), exportSize = U32(opt + 116);
            if (exportRva == 0u || exportSize < 40u) throw Invalid("No PE export directory");
            int e = Rva(exportRva);
            Bounds(e, 40);
            uint functions = U32(e + 20), names = U32(e + 24);
            if (names == 0 || names > 65535 || functions != names)
                throw Invalid("Expected named C ABI exports only");
            int ftab = Rva(U32(e + 28)), ntab = Rva(U32(e + 32)), otab = Rva(U32(e + 36));
            Bounds(ftab, checked((int)functions * 4));
            Bounds(ntab, checked((int)names * 4));
            Bounds(otab, checked((int)names * 2));
            var symbols = new HashSet<string>(StringComparer.Ordinal);
            var ordinalIndices = new HashSet<ushort>();
            for (int i = 0; i < (int)names; ++i)
            {
                string name = CString(U32(ntab + i * 4));
                ushort ord = U16(otab + i * 2);
                if (ord >= functions || !ordinalIndices.Add(ord) || !symbols.Add(name))
                    throw Invalid("Invalid or duplicate export");
                uint entry = U32(ftab + ord * 4);
                if (entry == 0u || ((ulong)entry >= exportRva && (ulong)entry < (ulong)exportRva + exportSize))
                    throw Invalid("Missing/forwarded export: " + name);
                Rva(entry);
            }
            var ordered = new string[symbols.Count];
            symbols.CopyTo(ordered);
            Array.Sort(ordered, StringComparer.Ordinal);
            return ordered;
        }
    }

    public static string[] GetX64DllExports(string path) { return new Image(path).Exports(); }
}
