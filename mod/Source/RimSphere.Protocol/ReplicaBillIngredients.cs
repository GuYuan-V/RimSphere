using System.Security.Cryptography;

namespace RimSphere.Protocol;

public sealed partial class ReplicaBills
{
    // Former readers reject this as an invalid reference, rather than interpreting
    // a compact permission set as an empty filter. Old tables keep their encoding.
    private const byte CatalogFilter = 255;

    /// <summary>
    /// Immutable, ordinally sorted ThingDef names. The wire format never uses game
    /// indices or short hashes, which may differ even when package IDs match.
    /// </summary>
    public sealed class IngredientCatalog
    {
        private readonly string[] _names;
        private readonly Dictionary<string, int> _indexes;
        private readonly byte[] _digest;
        private int Width => (_names.Length + 7) / 8;
        internal int SizeBound => _digest.Length + Width + 6;

        public IngredientCatalog(IEnumerable<string> names)
        {
            _names = names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (_names.Length > ProtocolConstants.MaxListLength)
                throw new InvalidDataException("Too many ingredient definitions.");
            _indexes = new(_names.Length, StringComparer.Ordinal);
            using var w = new BinaryPackWriter();
            for (int i = 0; i < _names.Length; i++)
            {
                string name = _names[i];
                if (name is not { Length: > 0 and <= 256 } || name.Any(char.IsControl))
                    throw new InvalidDataException("Invalid ingredient definition.");
                _indexes.Add(name, i);
                w.WriteString(name);
            }
            _digest = SHA256.HashData(w.WrittenSpan);
        }

        internal void Write(BinaryPackWriter w, string[] allowed)
        {
            byte[] bits = new byte[Width];
            int previous = -1;
            foreach (string name in allowed)
            {
                if (!_indexes.TryGetValue(name, out int index) || index <= previous)
                    throw new InvalidDataException("Unknown, duplicate or unordered ingredient.");
                bits[index >> 3] |= (byte)(1 << (index & 7));
                previous = index;
            }
            w.WriteBytes(_digest);
            w.WriteBytes(bits);
        }

        internal string[] Read(ref BinaryPackReader r)
        {
            if (!r.ReadBytes().AsSpan().SequenceEqual(_digest))
                throw new InvalidDataException("生产清单材料定义不一致，请检查双方模组和设置。");
            byte[] bits = r.ReadBytes();
            int tail = _names.Length & 7;
            if (bits.Length != Width || tail != 0 && bits[^1] >> tail != 0)
                throw new InvalidDataException("Invalid ingredient bit set.");
            var result = new List<string>();
            for (int i = 0; i < _names.Length; i++)
                if ((bits[i >> 3] & (1 << (i & 7))) != 0) result.Add(_names[i]);
            return result.ToArray();
        }
    }
}
