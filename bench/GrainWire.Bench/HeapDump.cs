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
/// FastSerialization), which ships in no package. This reads the whole file, so that one cut off anywhere is refused,
/// but keeps in memory only the two parts of the graph it needs: each node's place, and the nodes themselves. It skips
/// the nodes' addresses and the names of the types' modules. Checked against the reader of dotnet-gcdump 10.0.750501.
/// </para>
/// </remarks>
/// <param name="TotalBytes">The dump's own total of the heap, which the objects' sizes add up to exactly.</param>
/// <param name="Objects">How many objects the dump holds, its own nodes included (they have no bytes).</param>
/// <param name="Types">Every type with at least one object, in the dump's order.</param>
public sealed record HeapDump(long TotalBytes, long Objects, IReadOnlyList<HeapType> Types)
{
    /// <summary>Reads a ".gcdump" file.</summary>
    /// <exception cref="InvalidDataException">The file is not a heap dump this can read, is cut off, or was sampled.</exception>
    /// <exception cref="IOException">The file could not be opened or read.</exception>
    public static HeapDump Read(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1 << 16);
        return Read(file);
    }

    /// <summary>Reads the bytes of a ".gcdump" file.</summary>
    /// <exception cref="InvalidDataException">
    /// The bytes are not a heap dump this can read, are cut off, or come from a sampled dump, whose objects are not the
    /// whole heap. dotnet-gcdump never samples.
    /// </exception>
    public static HeapDump Read(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using MemoryStream stream = new(bytes, writable: false);
        return Read(stream);
    }

    private static HeapDump Read(Stream stream)
    {
        try
        {
            return new Reader(stream).ReadDump();
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("The heap dump ends too early.", e);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            // A position or a length past the end of a part: the file is cut off, or a field was misread.
            throw new InvalidDataException("The heap dump ends too early, or a field of it does not fit.", e);
        }
    }

    /// <summary>A reader of FastSerialization's stream, for the objects that a ".gcdump" file holds.</summary>
    private sealed class Reader(Stream stream)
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
        private const byte SkipRegion = 12;
        private const byte TaggedString = 13;
        private const byte Blob = 14;

        // A node's offset in the graph's blob when it has no definition.
        private const uint UndefinedNode = uint.MaxValue;

        private readonly long _length = stream.Length;

        // Where each forward reference points, and where the objects end: from the stream's trailer.
        private long[] _forwardReferences = [];
        private long _endOfObjects;

        public HeapDump ReadDump()
        {
            ReadTrailer();
            stream.Position = 0;
            if (ReadInt32() != Signature.Length || Encoding.ASCII.GetString(ReadBytes(Signature.Length)) != Signature)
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
            int addresses = ReadNonNegativeInt32("addresses");
            Skip(addresses * 8L);
            SkipToEndOfObject();

            ReadByte();     // whether the process is 64-bit, again
            float countMultiplier = ReadSingle();
            float sizeMultiplier = ReadSingle();
            if (countMultiplier != 1 || sizeMultiplier != 1)
            {
                throw new InvalidDataException($"The heap dump was sampled (its objects are multiplied by {countMultiplier} in count and {sizeMultiplier} in size), so its objects are not the whole heap.");
            }

            // The dump's other fields (GCHeapDump's FromStream), then what a newer writer added, tagged, and the dump's end.
            ExpectNull("information about a JavaScript heap");
            ExpectNull("information about the .NET heap's segments");
            SkipString();       // the collection's log
            Skip(8);            // when the dump was taken
            SkipString();       // the machine's name
            SkipString();       // the process's name
            Skip(4 + 8 + 8);    // the process's id, its committed memory and its working set
            int multipliersByType = ReadNonNegativeInt32("multipliers by type");
            if (multipliersByType != 0)
            {
                throw new InvalidDataException($"The heap dump was sampled (it has {multipliersByType:N0} multipliers by type), so its objects are not the whole heap.");
            }

            SkipToEndOfObject();
            ExpectTag(EndObject, "the end of the stream's objects");
            if (stream.Position != _endOfObjects)
            {
                throw new InvalidDataException($"The heap dump's objects end at {stream.Position:N0}, but its trailer says they end at {_endOfObjects:N0}.");
            }

            return dump;
        }

        /// <summary>
        /// The end of FastSerialization's stream: the table of its forward references, then a trailer that holds where
        /// the table starts, then where the trailer starts. A file cut off, or with bytes after its end, has no such end.
        /// </summary>
        private void ReadTrailer()
        {
            if (_length < 12)
            {
                throw new EndOfStreamException();
            }

            stream.Position = _length - 4;
            long trailer = ReadInt32();
            if (trailer < 0 || trailer > _length - 8)
            {
                throw CutOff($"its last bytes point to a trailer at {trailer:N0}");
            }

            stream.Position = trailer;
            long table = ReadInt32();
            if (table < 0 || table > trailer - 4)
            {
                throw CutOff($"its trailer points to a table at {table:N0}");
            }

            stream.Position = table;
            int count = ReadInt32();
            if (count < 0 || table + 4 + (count * 4L) != trailer)
            {
                throw CutOff($"its table of {count:N0} forward references does not end where its trailer starts");
            }

            _forwardReferences = new long[count];
            for (int i = 0; i < count; i++)
            {
                long label = ReadInt32();
                if (label < 0 || label > table)
                {
                    throw CutOff($"forward reference {i} points to {label:N0}");
                }

                _forwardReferences[i] = label;
            }

            _endOfObjects = table;

            static InvalidDataException CutOff(string what) =>
                new($"The heap dump does not end as FastSerialization ends a stream: {what}. It is cut off, or has bytes after its end.");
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
                SkipString();   // the module
            }

            int nodeCount = ReadNonNegativeInt32("nodes");
            ReadOnlySpan<byte> labels = ReadBytes(checked(nodeCount * 4));
            int blobLength = ReadNonNegativeInt32("bytes of nodes");
            ReadOnlySpan<byte> blob = ReadBytes(blobLength);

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
        /// values, regions it can skip, and whole objects, up to the object's own end.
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
                        SkipString();
                        break;
                    case Blob:
                        Skip(ReadNonNegativeInt32("bytes of a blob"));
                        break;
                    case SkipRegion:
                        // A tagged object: a forward reference to its end, then the object, which the reference skips.
                        SkipRegionTo(ReadInt32());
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
                        throw new InvalidDataException($"Unexpected tag {tag} at {stream.Position - 1:N0} in the heap dump.");
                }
            }
        }

        private void SkipRegionTo(int forwardReference)
        {
            if ((uint)forwardReference >= (uint)_forwardReferences.Length)
            {
                throw new InvalidDataException($"The heap dump skips a region to forward reference {forwardReference}, which its table does not hold.");
            }

            long end = _forwardReferences[forwardReference];
            if (end < stream.Position || end > _endOfObjects)
            {
                throw new InvalidDataException($"The heap dump skips a region from {stream.Position:N0} to {end:N0}, outside its objects.");
            }

            stream.Position = end;
        }

        private void ExpectTag(byte tag, string what)
        {
            byte found = ReadByte();
            if (found != tag)
            {
                throw new InvalidDataException($"Not a heap dump this can read: tag {found} where {what} should start, at {stream.Position - 1:N0}.");
            }
        }

        /// <summary>An object that dotnet-gcdump writes as null; anything else is refused, since this cannot skip it.</summary>
        private void ExpectNull(string what)
        {
            byte found = ReadByte();
            if (found != NullReference)
            {
                throw new InvalidDataException($"The heap dump holds {what} (tag {found} at {stream.Position - 1:N0}), which dotnet-gcdump does not write and this does not read.");
            }
        }

        private string? ReadString() => ReadString(keep: true);

        private void SkipString() => ReadString(keep: false);

        /// <summary>
        /// A string as FastSerialization writes it: its number of characters (-1 for null), then each character in one to
        /// three bytes, as UTF-8 writes characters below U+10000. Without <paramref name="keep"/>, the characters are only
        /// passed over, and nothing is allocated.
        /// </summary>
        private string? ReadString(bool keep)
        {
            int length = ReadInt32();
            if (length == -1)
            {
                return null;
            }

            if (length < 0 || length > _length - stream.Position)
            {
                throw new InvalidDataException($"A string of {length:N0} characters at {stream.Position - 4:N0} does not fit in the heap dump.");
            }

            StringBuilder? text = keep ? new(length) : null;
            for (int i = 0; i < length; i++)
            {
                int b = ReadByte();
                char character = b switch
                {
                    < 0x80 => (char)b,
                    < 0xE0 => (char)(((b & 0x1F) << 6) | (ReadByte() & 0x3F)),
                    _ => (char)(((b & 0x0F) << 12) | ((ReadByte() & 0x3F) << 6) | (ReadByte() & 0x3F)),
                };
                text?.Append(character);
            }

            return text?.ToString();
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

        /// <summary>The next bytes, in an array of their own: only for the parts of the graph this keeps.</summary>
        private byte[] ReadBytes(int length)
        {
            CheckRemaining(length);
            byte[] bytes = GC.AllocateUninitializedArray<byte>(length);
            stream.ReadExactly(bytes);
            return bytes;
        }

        private void Skip(long length)
        {
            CheckRemaining(length);
            stream.Position += length;
        }

        private void CheckRemaining(long length)
        {
            if (length < 0 || length > _length - stream.Position)
            {
                throw new EndOfStreamException();
            }
        }

        private byte ReadByte()
        {
            int b = stream.ReadByte();
            return b >= 0 ? (byte)b : throw new EndOfStreamException();
        }

        private int ReadInt32()
        {
            Span<byte> bytes = stackalloc byte[4];
            stream.ReadExactly(bytes);
            return BinaryPrimitives.ReadInt32LittleEndian(bytes);
        }

        private long ReadInt64()
        {
            Span<byte> bytes = stackalloc byte[8];
            stream.ReadExactly(bytes);
            return BinaryPrimitives.ReadInt64LittleEndian(bytes);
        }

        private float ReadSingle()
        {
            Span<byte> bytes = stackalloc byte[4];
            stream.ReadExactly(bytes);
            return BinaryPrimitives.ReadSingleLittleEndian(bytes);
        }
    }
}
