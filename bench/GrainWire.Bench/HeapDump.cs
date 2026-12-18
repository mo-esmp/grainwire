using System.Buffers.Binary;
using System.Text;

namespace GrainWire.Bench;

/// <summary>The objects of one type in a heap dump.</summary>
/// <param name="Name">The type's name as the dump gives it, with a size class such as " (Bytes &gt; 1K)" for large arrays and strings.</param>
/// <param name="Objects">How many objects of the type the dump holds.</param>
/// <param name="Bytes">Their own bytes, each object at its own size; what they point to is counted under its own type.</param>
public readonly record struct HeapType(string Name, long Objects, long Bytes);

/// <summary>
/// The objects of a heap dump that dotnet-gcdump wrote (a ".gcdump" file), summed by type: every object at its own
/// size, so that the types add up to the dump's own total.
/// </summary>
/// <remarks>
/// <para>
/// "dotnet-gcdump report" prints one size per type: for a class it is the size of every object, but for strings and
/// arrays it is the size of one of them (an empty string shows as 22 bytes), so its size × count is far from the bytes
/// of those types. The dump itself holds each object's own size, and this reads it.
/// </para>
/// <para>
/// The file is the format of dotnet-gcdump's own reader (its <c>GCHeapDump</c> and <c>MemoryGraph</c>, read with
/// FastSerialization), which ships in no package; this reads the part of it that holds the objects, and stops after the
/// two numbers that say whether the dump was sampled. Checked against the reader of dotnet-gcdump 10.0.750501.
/// </para>
/// </remarks>
/// <param name="TotalBytes">The dump's own total of the heap, which the objects' sizes add up to exactly.</param>
/// <param name="Objects">How many objects the dump holds, its own nodes included (they have no bytes).</param>
/// <param name="Types">Every type with at least one object, in the dump's order.</param>
public sealed record HeapDump(long TotalBytes, long Objects, IReadOnlyList<HeapType> Types)
{
    /// <summary>Reads a ".gcdump" file.</summary>
    /// <exception cref="InvalidDataException">The file is not a heap dump this can read, is cut off, or was sampled.</exception>
    public static HeapDump Read(string path) => Read(File.ReadAllBytes(path));

    /// <summary>Reads the bytes of a ".gcdump" file.</summary>
    /// <exception cref="InvalidDataException">
    /// The bytes are not a heap dump this can read, are cut off, or come from a sampled dump, whose objects are not the
    /// whole heap. dotnet-gcdump never samples.
    /// </exception>
    public static HeapDump Read(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        try
        {
            return new Reader(bytes).ReadDump();
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            // A position or a length past the end: the file is cut off, or a field was misread.
            throw new InvalidDataException("The heap dump ends too early.", e);
        }
    }

    /// <summary>A forward-only reader of FastSerialization's stream, for the objects that a ".gcdump" file holds.</summary>
    private ref struct Reader(byte[] bytes)
    {
        private const string Signature = "!FastSerialization.1";

        // FastSerialization's tags (its enum Tags).
        private const byte NullReference = 1;
        private const byte ObjectReference = 2;
        private const byte ForwardReference = 3;
        private const byte BeginObject = 4;
        private const byte BeginPrivateObject = 5;
        private const byte EndObject = 6;
        private const byte ForwardDefinition = 7;
        private const byte TaggedByte = 8;
        private const byte TaggedInt16 = 9;
        private const byte TaggedInt32 = 10;
        private const byte TaggedInt64 = 11;
        private const byte TaggedString = 13;
        private const byte Blob = 14;

        // A node's offset in the graph's blob when it has no definition.
        private const uint UndefinedNode = uint.MaxValue;

        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private int _position;

        public HeapDump ReadDump()
        {
            if (ReadInt32() != Signature.Length || Encoding.ASCII.GetString(Take(Signature.Length)) != Signature)
            {
                throw new InvalidDataException("Not a heap dump: the file does not start with FastSerialization's signature.");
            }

            ExpectTag(BeginObject, "the dump");
            (string dumpType, int dumpVersion, _) = ReadType();
            if (dumpType != "GCHeapDump" || dumpVersion < 9)
            {
                // Before version 9 the dump was laid out differently, and version 8 is refused by dotnet-gcdump itself.
                throw new InvalidDataException($"Not a heap dump this can read: {dumpType}, version {dumpVersion}.");
            }

            ExpectTag(BeginObject, "the graph");
            (string graphType, _, int graphMinimumReader) = ReadType();
            if (graphType != "Graphs.MemoryGraph")
            {
                throw new InvalidDataException($"The heap dump's graph is a {graphType}, not a Graphs.MemoryGraph.");
            }

            if (graphMinimumReader >= 1)
            {
                // Then the graph has types known only by their id and module, which only .NET Native wrote.
                throw new InvalidDataException("The heap dump's graph has deferred types, which this does not read.");
            }

            HeapDump dump = ReadGraph();

            // The rest of the graph: each node's address, then whether it is 64-bit, tagged.
            int addresses = ReadInt32();
            Skip(checked(addresses * 8L));
            SkipToEndOfObject();

            ReadByte();     // whether the process is 64-bit, again
            float countMultiplier = ReadSingle();
            float sizeMultiplier = ReadSingle();
            if (countMultiplier != 1 || sizeMultiplier != 1)
            {
                throw new InvalidDataException($"The heap dump was sampled (its objects are multiplied by {countMultiplier} in count and {sizeMultiplier} in size), so its objects are not the whole heap.");
            }

            return dump;
        }

        /// <summary>The fields of a Graph (its <c>FromStream</c>), with each node's type and size read from its blob.</summary>
        private HeapDump ReadGraph()
        {
            long totalBytes = ReadInt64();
            ReadInt32();    // the root node
            int typeCount = ReadNonNegativeInt32("types");
            string[] names = new string[typeCount];
            int[] sizes = new int[typeCount];
            for (int i = 0; i < typeCount; i++)
            {
                names[i] = ReadString() ?? "";
                sizes[i] = ReadInt32();
                ReadString();   // the module
            }

            int nodeCount = ReadNonNegativeInt32("nodes");
            ReadOnlySpan<byte> labels = Take(checked(nodeCount * 4));
            int blobLength = ReadNonNegativeInt32("bytes of nodes");
            ReadOnlySpan<byte> blob = Take(blobLength);

            long[] objects = new long[typeCount];
            long[] bytesOfType = new long[typeCount];
            for (int node = 0; node < nodeCount; node++)
            {
                uint label = BinaryPrimitives.ReadUInt32LittleEndian(labels[(node * 4)..]);
                if (label == UndefinedNode || label >= (uint)blob.Length)
                {
                    throw new InvalidDataException($"Node {node} of the heap dump has no definition.");
                }

                int at = (int)label;
                int typeAndSize = ReadCompressedInt(blob, ref at);
                int type = typeAndSize >> 1;
                if ((uint)type >= (uint)typeCount)
                {
                    throw new InvalidDataException($"Node {node} of the heap dump has a type ({type}) the dump does not list.");
                }

                // The low bit says whether the node's size follows; if not, it is the type's.
                int size = (typeAndSize & 1) != 0 ? ReadCompressedInt(blob, ref at) : sizes[type];
                objects[type]++;
                bytesOfType[type] += size;
            }

            List<HeapType> types = [];
            long sum = 0;
            for (int i = 0; i < typeCount; i++)
            {
                if (objects[i] > 0)
                {
                    types.Add(new HeapType(names[i], objects[i], bytesOfType[i]));
                    sum += bytesOfType[i];
                }
            }

            if (sum != totalBytes)
            {
                throw new InvalidDataException($"The objects of the heap dump add up to {sum:N0} bytes, but the dump says {totalBytes:N0}.");
            }

            return new HeapDump(totalBytes, nodeCount, types);
        }

        /// <summary>
        /// The type of an object (a SerializationType): its own type, which is always "a type", then its version, the
        /// oldest reader's version and its name.
        /// </summary>
        private (string Name, int Version, int MinimumReader) ReadType()
        {
            ExpectTag(BeginObject, "a type");
            ExpectTag(NullReference, "the type of a type");
            int version = ReadInt32();
            int minimumReader = ReadInt32();
            string name = ReadString() ?? "";
            SkipToEndOfObject();
            return (name, version, minimumReader);
        }

        /// <summary>
        /// Skips what a newer writer added to the end of an object, as FastSerialization does after every object: tagged
        /// values and whole objects, up to the object's own end.
        /// </summary>
        private void SkipToEndOfObject()
        {
            int nesting = 0;
            while (true)
            {
                byte tag = ReadByte();
                switch (tag)
                {
                    case TaggedByte:
                        Skip(1);
                        break;
                    case TaggedInt16:
                        Skip(2);
                        break;
                    case TaggedInt32:
                    case ForwardDefinition:
                    case ForwardReference:
                    case ObjectReference:
                        Skip(4);
                        break;
                    case TaggedInt64:
                        Skip(8);
                        break;
                    case TaggedString:
                        ReadString();
                        break;
                    case Blob:
                        Skip(ReadNonNegativeInt32("bytes of a blob"));
                        break;
                    case NullReference:
                        break;
                    case BeginObject:
                    case BeginPrivateObject:
                        nesting++;
                        break;
                    case EndObject:
                        if (--nesting < 0)
                        {
                            return;
                        }

                        break;
                    default:
                        // A region skipped by a forward reference would need the stream's table of them; the parts read
                        // here have none.
                        throw new InvalidDataException($"Unexpected tag {tag} at {_position - 1:N0} in the heap dump.");
                }
            }
        }

        private void ExpectTag(byte tag, string what)
        {
            byte found = ReadByte();
            if (found != tag)
            {
                throw new InvalidDataException($"Not a heap dump this can read: tag {found} where {what} should start, at {_position - 1:N0}.");
            }
        }

        /// <summary>
        /// A string as FastSerialization writes it: its number of characters (-1 for null), then each character in one to
        /// three bytes, as UTF-8 writes characters below U+10000.
        /// </summary>
        private string? ReadString()
        {
            int length = ReadInt32();
            if (length == -1)
            {
                return null;
            }

            if (length < 0 || length > _bytes.Length - _position)
            {
                throw new InvalidDataException($"A string of {length:N0} characters at {_position - 4:N0} does not fit in the heap dump.");
            }

            StringBuilder text = new(length);
            for (int i = 0; i < length; i++)
            {
                int b = ReadByte();
                text.Append(b switch
                {
                    < 0x80 => (char)b,
                    < 0xE0 => (char)(((b & 0x1F) << 6) | (ReadByte() & 0x3F)),
                    _ => (char)(((b & 0x0F) << 12) | ((ReadByte() & 0x3F) << 6) | (ReadByte() & 0x3F)),
                });
            }

            return text.ToString();
        }

        /// <summary>
        /// A node's number in the graph's compressed form: 7 bits a byte, the first sign-extended, the high bit set on
        /// every byte but the last (Graph's <c>ReadCompressedInt</c>).
        /// </summary>
        private static int ReadCompressedInt(ReadOnlySpan<byte> blob, ref int at)
        {
            byte b = blob[at++];
            int value = (sbyte)(b << 1) >> 1;
            for (int i = 0; i < 4 && (b & 0x80) != 0; i++)
            {
                b = blob[at++];
                value = (value << 7) + (i < 3 ? b & 0x7F : b);
            }

            return value;
        }

        private int ReadNonNegativeInt32(string what)
        {
            int value = ReadInt32();
            if (value < 0)
            {
                throw new InvalidDataException($"The heap dump gives a negative number of {what}: {value:N0}.");
            }

            return value;
        }

        private ReadOnlySpan<byte> Take(long length)
        {
            ReadOnlySpan<byte> taken = _bytes.Slice(_position, checked((int)length));
            _position += (int)length;
            return taken;
        }

        private void Skip(long length) => Take(length);

        private byte ReadByte() => Take(1)[0];

        private int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

        private long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

        private float ReadSingle() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
    }
}
