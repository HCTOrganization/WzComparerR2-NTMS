using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;

namespace WzComparerR2.Encoders
{
    /// <summary>
    /// Writes animated lossless WebP files (RIFF + VP8L) without any external dependency.
    /// </summary>
    public class WebPEncoder : GifEncoder
    {
        private const int ColorCacheBits = 10;
        private const int ColorCacheSize = 1 << ColorCacheBits;
        private const int HashTableBits = 16;
        private const int HashTableSize = 1 << HashTableBits;
        private const int MaxCopyLength = 4096;
        private const int MaxDistanceCodeValue = 1048576;
        private const int MinMatchLength = 4;
        private const int MaxFrameDuration = 0xFFFFFF;

        private static readonly int[] CodeLengthCodeOrder = new[]
        {
            17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15
        };

        private FileStream stream;
        private long riffSizePosition;
        private uint[] previousPixels;
        private bool hasPreviousFrame;
        private int frameCount;

        public override GifEncoderCompatibility Compatibility => new GifEncoderCompatibility()
        {
            IsFixedFrameRate = false,
            MinFrameDelay = 1,
            MaxFrameDelay = MaxFrameDuration,
            FrameDelayStep = 1,
            AlphaSupportMode = AlphaSupportMode.FullAlpha,
            DefaultExtension = ".webp",
            SupportedExtensions = new[] { ".webp" },
        };

        public override void Init(string fileName, int width, int height)
        {
            base.Init(fileName, width, height);

            if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
            {
                throw new ArgumentOutOfRangeException(nameof(width), "WebP canvas size must be between 1 and 16384 pixels.");
            }

            this.stream = new FileStream(fileName, FileMode.Create, FileAccess.Write, FileShare.Read);
            this.previousPixels = new uint[width * height];
            this.hasPreviousFrame = false;
            this.frameCount = 0;

            this.WriteAscii("RIFF");
            this.riffSizePosition = this.stream.Position;
            this.WriteUInt32(0);

            this.WriteAscii("WEBP");

            // VP8X chunk
            this.WriteAscii("VP8X");
            this.WriteUInt32(10);
            this.WriteByte(0x12); // animation + alpha
            this.WriteByte(0);
            this.WriteByte(0);
            this.WriteByte(0);
            this.WriteUInt24(width - 1);
            this.WriteUInt24(height - 1);

            // ANIM chunk
            this.WriteAscii("ANIM");
            this.WriteUInt32(6);
            this.WriteUInt32(0); // background color (transparent black)
            this.WriteUInt16(0); // loop count: infinite
        }

        public unsafe override void AppendFrame(IntPtr pBuffer, int delay)
        {
            if (this.stream == null)
            {
                throw new InvalidOperationException("The encoder has not been initialized.");
            }

            int width = this.Width;
            int height = this.Height;
            int pixelCount = width * height;
            uint[] current = new uint[pixelCount];

            byte* src = (byte*)pBuffer.ToPointer();
            for (int i = 0; i < pixelCount; i++)
            {
                current[i] = (uint)(src[0] | (src[1] << 8) | (src[2] << 16) | (src[3] << 24));
                src += 4;
            }

            int x, y, frameWidth, frameHeight;
            if (!this.hasPreviousFrame)
            {
                x = 0;
                y = 0;
                frameWidth = width;
                frameHeight = height;
            }
            else
            {
                int minX = width, minY = height, maxX = -1, maxY = -1;
                for (int row = 0; row < height; row++)
                {
                    int offset = row * width;
                    for (int col = 0; col < width; col++)
                    {
                        if (current[offset + col] != this.previousPixels[offset + col])
                        {
                            if (col < minX) minX = col;
                            if (col > maxX) maxX = col;
                            if (row < minY) minY = row;
                            if (row > maxY) maxY = row;
                        }
                    }
                }

                if (maxX < 0)
                {
                    // Nothing changed: re-write the top-left pixel so the canvas stays identical.
                    x = 0;
                    y = 0;
                    frameWidth = 1;
                    frameHeight = 1;
                }
                else
                {
                    // Frame offsets are stored divided by two.
                    x = minX & ~1;
                    y = minY & ~1;
                    frameWidth = maxX - x + 1;
                    frameHeight = maxY - y + 1;
                }
            }

            uint[] framePixels;
            if (x == 0 && y == 0 && frameWidth == width && frameHeight == height)
            {
                framePixels = current;
            }
            else
            {
                framePixels = new uint[frameWidth * frameHeight];
                for (int row = 0; row < frameHeight; row++)
                {
                    Array.Copy(current, (y + row) * width + x, framePixels, row * frameWidth, frameWidth);
                }
            }

            byte[] vp8l = this.EncodeVP8L(framePixels, frameWidth, frameHeight);
            this.WriteFrame(x, y, frameWidth, frameHeight, delay, vp8l);

            Array.Copy(current, this.previousPixels, pixelCount);
            this.hasPreviousFrame = true;
            this.frameCount++;
        }

        private void WriteFrame(int x, int y, int frameWidth, int frameHeight, int delay, byte[] vp8l)
        {
            int duration = Math.Max(1, Math.Min(delay, MaxFrameDuration));
            int padding = vp8l.Length & 1;
            int payloadSize = 16 + 8 + vp8l.Length + padding;

            this.WriteAscii("ANMF");
            this.WriteUInt32((uint)payloadSize);
            this.WriteUInt24(x >> 1);
            this.WriteUInt24(y >> 1);
            this.WriteUInt24(frameWidth - 1);
            this.WriteUInt24(frameHeight - 1);
            this.WriteUInt24(duration);
            this.WriteByte(0x02); // blend: no, disposal: none

            this.WriteAscii("VP8L");
            this.WriteUInt32((uint)vp8l.Length);
            this.stream.Write(vp8l, 0, vp8l.Length);
            if (padding != 0)
            {
                this.WriteByte(0);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && this.stream != null)
            {
                if (this.frameCount == 0)
                {
                    this.WriteFrame(0, 0, 1, 1, 1, this.EncodeVP8L(new uint[1], 1, 1));
                }

                this.stream.Flush();
                long fileSize = this.stream.Length - 8;
                this.stream.Position = this.riffSizePosition;
                this.WriteUInt32((uint)fileSize);
                this.stream.Flush();
                this.stream.Dispose();
                this.stream = null;
            }

            base.Dispose(disposing);
        }

        private byte[] EncodeVP8L(uint[] pixels, int width, int height)
        {
            int[] greenHistogram = new int[256 + 24 + ColorCacheSize];
            int[] redHistogram = new int[256];
            int[] blueHistogram = new int[256];
            int[] alphaHistogram = new int[256];
            int[] distanceHistogram = new int[40];

            List<PixelToken> tokens = new List<PixelToken>(Math.Min(pixels.Length, 1024));
            uint[] colorCache = new uint[ColorCacheSize];
            int[] hashHeads = new int[HashTableSize];
            for (int i = 0; i < hashHeads.Length; i++)
            {
                hashHeads[i] = -1;
            }

            bool alphaUsed = false;
            for (int i = 0; i < pixels.Length; i++)
            {
                if ((pixels[i] >> 24) != 0xFF)
                {
                    alphaUsed = true;
                    break;
                }
            }

            int position = 0;
            while (position < pixels.Length)
            {
                uint color = pixels[position];
                int hash = PixelHash(color);
                int candidate = hashHeads[hash];
                hashHeads[hash] = position;

                int matchLength = 0;
                int matchDistance = 0;
                if (candidate >= 0)
                {
                    int distance = position - candidate;
                    if (distance <= MaxDistanceCodeValue - 120 && pixels[candidate] == color)
                    {
                        int maxLength = Math.Min(MaxCopyLength, pixels.Length - position);
                        int length = 1;
                        while (length < maxLength && pixels[candidate + length] == pixels[position + length])
                        {
                            length++;
                        }

                        if (length >= MinMatchLength)
                        {
                            matchLength = length;
                            matchDistance = distance;
                        }
                    }
                }

                if (matchLength > 0)
                {
                    int lengthCode, lengthExtraBits, lengthExtra;
                    PrefixEncode(matchLength, out lengthCode, out lengthExtraBits, out lengthExtra);

                    int distanceCode, distanceExtraBits, distanceExtra;
                    PrefixEncode(matchDistance + 120, out distanceCode, out distanceExtraBits, out distanceExtra);

                    greenHistogram[256 + lengthCode]++;
                    distanceHistogram[distanceCode]++;

                    PixelToken token = new PixelToken
                    {
                        Kind = TokenKind.Match,
                        Value = lengthCode,
                        Extra = lengthExtra,
                        ExtraBits = lengthExtraBits,
                        DistanceCode = distanceCode,
                        DistanceExtra = distanceExtra,
                        DistanceExtraBits = distanceExtraBits,
                    };
                    tokens.Add(token);

                    int end = position + matchLength;
                    for (int i = position + 1; i < end; i++)
                    {
                        hashHeads[PixelHash(pixels[i])] = i;
                    }
                    for (int i = position; i < end; i++)
                    {
                        colorCache[CacheHash(pixels[i])] = pixels[i];
                    }
                    position = end;
                }
                else
                {
                    int cacheIndex = CacheHash(color);
                    if (colorCache[cacheIndex] == color)
                    {
                        greenHistogram[256 + 24 + cacheIndex]++;
                        tokens.Add(new PixelToken { Kind = TokenKind.ColorCache, Value = cacheIndex });
                    }
                    else
                    {
                        greenHistogram[(int)((color >> 8) & 0xFF)]++;
                        redHistogram[(int)((color >> 16) & 0xFF)]++;
                        blueHistogram[(int)(color & 0xFF)]++;
                        alphaHistogram[(int)(color >> 24)]++;
                        colorCache[cacheIndex] = color;
                        tokens.Add(new PixelToken { Kind = TokenKind.Literal, Color = color });
                    }
                    position++;
                }
            }

            int[] greenLengths = BuildHuffmanLengths(greenHistogram, 15);
            int[] redLengths = BuildHuffmanLengths(redHistogram, 15);
            int[] blueLengths = BuildHuffmanLengths(blueHistogram, 15);
            int[] alphaLengths = BuildHuffmanLengths(alphaHistogram, 15);
            int[] distanceLengths = BuildHuffmanLengths(distanceHistogram, 15);

            Vp8lBitWriter writer = new Vp8lBitWriter();
            writer.PutBits(0x2F, 8);
            writer.PutBits((uint)(width - 1), 14);
            writer.PutBits((uint)(height - 1), 14);
            writer.PutBits(alphaUsed ? 1u : 0u, 1);
            writer.PutBits(0, 3);
            writer.PutBits(0, 1); // no transform
            writer.PutBits(1, 1); // use color cache
            writer.PutBits(ColorCacheBits, 4);
            writer.PutBits(0, 1); // single prefix code group

            HuffmanTree greenTree = WriteHuffmanTree(writer, greenLengths);
            HuffmanTree redTree = WriteHuffmanTree(writer, redLengths);
            HuffmanTree blueTree = WriteHuffmanTree(writer, blueLengths);
            HuffmanTree alphaTree = WriteHuffmanTree(writer, alphaLengths);
            HuffmanTree distanceTree = WriteHuffmanTree(writer, distanceLengths);

            foreach (PixelToken token in tokens)
            {
                switch (token.Kind)
                {
                    case TokenKind.Literal:
                        WriteSymbol(writer, greenTree, (int)((token.Color >> 8) & 0xFF));
                        WriteSymbol(writer, redTree, (int)((token.Color >> 16) & 0xFF));
                        WriteSymbol(writer, blueTree, (int)(token.Color & 0xFF));
                        WriteSymbol(writer, alphaTree, (int)(token.Color >> 24));
                        break;

                    case TokenKind.ColorCache:
                        WriteSymbol(writer, greenTree, 256 + 24 + token.Value);
                        break;

                    case TokenKind.Match:
                        WriteSymbol(writer, greenTree, 256 + token.Value);
                        writer.PutBits((uint)token.Extra, token.ExtraBits);
                        WriteSymbol(writer, distanceTree, token.DistanceCode);
                        writer.PutBits((uint)token.DistanceExtra, token.DistanceExtraBits);
                        break;
                }
            }

            return writer.Finish();
        }

        private static HuffmanTree WriteHuffmanTree(Vp8lBitWriter writer, int[] codeLengths)
        {
            int symbolCount = codeLengths.Length;
            int usedCount = 0;
            int symbol0 = -1;
            int symbol1 = -1;
            for (int i = 0; i < symbolCount; i++)
            {
                if (codeLengths[i] != 0)
                {
                    if (usedCount == 0) symbol0 = i;
                    else if (usedCount == 1) symbol1 = i;
                    usedCount++;
                }
            }

            if (usedCount == 0)
            {
                // Minimal empty tree: a single leaf for symbol 0.
                writer.PutBits(0x01, 4);
            }
            else if (usedCount <= 2 && symbol0 < 256 && (usedCount < 2 || symbol1 < 256))
            {
                writer.PutBits(1, 1);
                writer.PutBits((uint)(usedCount - 1), 1);
                if (symbol0 <= 1)
                {
                    writer.PutBits(0, 1);
                    writer.PutBits((uint)symbol0, 1);
                }
                else
                {
                    writer.PutBits(1, 1);
                    writer.PutBits((uint)symbol0, 8);
                }

                if (usedCount == 2)
                {
                    writer.PutBits((uint)symbol1, 8);
                }
            }
            else
            {
                writer.PutBits(0, 1);

                List<CodeLengthToken> tokens = RleCodeLengths(codeLengths, symbolCount);

                int[] codeLengthHistogram = new int[19];
                foreach (CodeLengthToken token in tokens)
                {
                    codeLengthHistogram[token.Code]++;
                }

                int[] codeLengthCodeLengths = BuildHuffmanLengths(codeLengthHistogram, 7);
                int[] codeLengthCodes = BuildHuffmanCodes(codeLengthCodeLengths, 7);

                writer.PutBits((uint)(CodeLengthCodeOrder.Length - 4), 4);
                for (int i = 0; i < CodeLengthCodeOrder.Length; i++)
                {
                    writer.PutBits((uint)codeLengthCodeLengths[CodeLengthCodeOrder[i]], 3);
                }

                writer.PutBits(0, 1); // no explicit max_symbol

                bool singleSymbol = CountNonZero(codeLengthCodeLengths) <= 1;
                foreach (CodeLengthToken token in tokens)
                {
                    if (!singleSymbol)
                    {
                        writer.PutBits((uint)codeLengthCodes[token.Code], codeLengthCodeLengths[token.Code]);
                    }

                    switch (token.Code)
                    {
                        case 16:
                            writer.PutBits(token.Extra, 2);
                            break;
                        case 17:
                            writer.PutBits(token.Extra, 3);
                            break;
                        case 18:
                            writer.PutBits(token.Extra, 7);
                            break;
                    }
                }
            }

            return new HuffmanTree
            {
                Codes = BuildHuffmanCodes(codeLengths, 15),
                WriteLengths = usedCount <= 1 ? new int[symbolCount] : codeLengths,
            };
        }

        private static void WriteSymbol(Vp8lBitWriter writer, HuffmanTree tree, int symbol)
        {
            int length = tree.WriteLengths[symbol];
            if (length > 0)
            {
                writer.PutBits((uint)tree.Codes[symbol], length);
            }
        }

        private static List<CodeLengthToken> RleCodeLengths(int[] codeLengths, int count)
        {
            List<CodeLengthToken> tokens = new List<CodeLengthToken>(count / 2 + 1);
            int previousValue = 8;
            int position = 0;

            while (position < count)
            {
                int value = codeLengths[position];
                int runLength = 1;
                while (position + runLength < count && codeLengths[position + runLength] == value)
                {
                    runLength++;
                }

                if (value == 0)
                {
                    int remaining = runLength;
                    while (remaining > 0)
                    {
                        if (remaining < 3)
                        {
                            for (int i = 0; i < remaining; i++)
                            {
                                tokens.Add(new CodeLengthToken { Code = 0 });
                            }
                            remaining = 0;
                        }
                        else if (remaining < 11)
                        {
                            tokens.Add(new CodeLengthToken { Code = 17, Extra = (byte)(remaining - 3) });
                            remaining = 0;
                        }
                        else if (remaining < 139)
                        {
                            tokens.Add(new CodeLengthToken { Code = 18, Extra = (byte)(remaining - 11) });
                            remaining = 0;
                        }
                        else
                        {
                            tokens.Add(new CodeLengthToken { Code = 18, Extra = 0x7F });
                            remaining -= 138;
                        }
                    }
                }
                else
                {
                    int remaining = runLength;
                    if (value != previousValue)
                    {
                        tokens.Add(new CodeLengthToken { Code = (byte)value });
                        remaining--;
                    }

                    while (remaining > 0)
                    {
                        if (remaining < 3)
                        {
                            for (int i = 0; i < remaining; i++)
                            {
                                tokens.Add(new CodeLengthToken { Code = (byte)value });
                            }
                            remaining = 0;
                        }
                        else if (remaining < 7)
                        {
                            tokens.Add(new CodeLengthToken { Code = 16, Extra = (byte)(remaining - 3) });
                            remaining = 0;
                        }
                        else
                        {
                            tokens.Add(new CodeLengthToken { Code = 16, Extra = 3 });
                            remaining -= 6;
                        }
                    }

                    previousValue = value;
                }

                position += runLength;
            }

            return tokens;
        }

        private static int[] BuildHuffmanLengths(int[] histogram, int maxLength)
        {
            int symbolCount = histogram.Length;
            int[] lengths = new int[symbolCount];
            int usedCount = 0;
            int firstUsed = -1;

            for (int i = 0; i < symbolCount; i++)
            {
                if (histogram[i] != 0)
                {
                    usedCount++;
                    if (firstUsed < 0) firstUsed = i;
                }
            }

            if (usedCount == 0)
            {
                return lengths;
            }

            if (usedCount == 1)
            {
                lengths[firstUsed] = 1;
                return lengths;
            }

            for (long countMin = 1; ; countMin <<= 1)
            {
                NodeHeap heap = new NodeHeap(usedCount * 2);
                Node[] pool = new Node[usedCount * 2];
                int poolCount = 0;

                for (int i = 0; i < symbolCount; i++)
                {
                    if (histogram[i] != 0)
                    {
                        heap.Push(new Node
                        {
                            Total = Math.Max(histogram[i], countMin),
                            Value = i,
                            Left = -1,
                            Right = -1,
                        });
                    }
                }

                while (heap.Count > 1)
                {
                    Node left = heap.Pop();
                    Node right = heap.Pop();

                    int leftIndex = poolCount;
                    pool[poolCount++] = left;
                    int rightIndex = poolCount;
                    pool[poolCount++] = right;

                    heap.Push(new Node
                    {
                        Total = left.Total + right.Total,
                        Value = -1,
                        Left = leftIndex,
                        Right = rightIndex,
                    });
                }

                Node root = heap.Pop();
                int maxDepth = AssignDepths(root, pool, lengths, 0);
                if (maxDepth <= maxLength)
                {
                    return lengths;
                }
            }
        }

        private static int AssignDepths(Node node, Node[] pool, int[] lengths, int depth)
        {
            if (node.Left < 0)
            {
                lengths[node.Value] = depth;
                return depth;
            }

            int leftDepth = AssignDepths(pool[node.Left], pool, lengths, depth + 1);
            int rightDepth = AssignDepths(pool[node.Right], pool, lengths, depth + 1);
            return Math.Max(leftDepth, rightDepth);
        }

        private static int[] BuildHuffmanCodes(int[] codeLengths, int maxLength)
        {
            int[] counts = new int[maxLength + 1];
            for (int i = 0; i < codeLengths.Length; i++)
            {
                int length = codeLengths[i];
                if (length > 0 && length <= maxLength)
                {
                    counts[length]++;
                }
            }

            int[] nextCode = new int[maxLength + 1];
            int code = 0;
            for (int length = 1; length <= maxLength; length++)
            {
                code = (code + counts[length - 1]) << 1;
                nextCode[length] = code;
            }

            int[] codes = new int[codeLengths.Length];
            for (int symbol = 0; symbol < codeLengths.Length; symbol++)
            {
                int length = codeLengths[symbol];
                if (length > 0)
                {
                    codes[symbol] = ReverseBits(nextCode[length]++, length);
                }
            }

            return codes;
        }

        private static int ReverseBits(int value, int length)
        {
            int result = 0;
            for (int i = 0; i < length; i++)
            {
                result = (result << 1) | (value & 1);
                value >>= 1;
            }
            return result;
        }

        private static int CountNonZero(int[] values)
        {
            int count = 0;
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] != 0) count++;
            }
            return count;
        }

        private static void PrefixEncode(int value, out int prefixCode, out int extraBits, out int extraValue)
        {
            if (value <= 4)
            {
                prefixCode = value - 1;
                extraBits = 0;
                extraValue = 0;
                return;
            }

            for (int code = 4; code < 40; code++)
            {
                int bits = (code - 2) >> 1;
                int offset = (2 + (code & 1)) << bits;
                int maxValue = offset + (1 << bits);
                if (value <= maxValue)
                {
                    prefixCode = code;
                    extraBits = bits;
                    extraValue = value - offset - 1;
                    return;
                }
            }

            throw new ArgumentOutOfRangeException(nameof(value));
        }

        private static int PixelHash(uint color)
        {
            unchecked
            {
                return (int)((color * 0x1E35A7BDu) >> 16) & (HashTableSize - 1);
            }
        }

        private static int CacheHash(uint color)
        {
            unchecked
            {
                return (int)((color * 0x1E35A7BDu) >> (32 - ColorCacheBits));
            }
        }

        private void WriteAscii(string value)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(value);
            this.stream.Write(bytes, 0, bytes.Length);
        }

        private void WriteByte(byte value)
        {
            this.stream.WriteByte(value);
        }

        private void WriteUInt16(ushort value)
        {
            this.stream.WriteByte((byte)value);
            this.stream.WriteByte((byte)(value >> 8));
        }

        private void WriteUInt24(int value)
        {
            this.stream.WriteByte((byte)value);
            this.stream.WriteByte((byte)(value >> 8));
            this.stream.WriteByte((byte)(value >> 16));
        }

        private void WriteUInt32(uint value)
        {
            this.stream.WriteByte((byte)value);
            this.stream.WriteByte((byte)(value >> 8));
            this.stream.WriteByte((byte)(value >> 16));
            this.stream.WriteByte((byte)(value >> 24));
        }

        private enum TokenKind
        {
            Literal,
            ColorCache,
            Match,
        }

        private struct PixelToken
        {
            public TokenKind Kind;
            public uint Color;
            public int Value;
            public int Extra;
            public int ExtraBits;
            public int DistanceCode;
            public int DistanceExtra;
            public int DistanceExtraBits;
        }

        private struct CodeLengthToken
        {
            public byte Code;
            public byte Extra;
        }

        private sealed class HuffmanTree
        {
            public int[] Codes;
            public int[] WriteLengths;
        }

        private struct Node
        {
            public long Total;
            public int Value;
            public int Left;
            public int Right;
        }

        private sealed class NodeHeap
        {
            private Node[] items;

            public NodeHeap(int capacity)
            {
                this.items = new Node[Math.Max(capacity, 4)];
            }

            public int Count { get; private set; }

            public void Push(Node node)
            {
                if (this.Count == this.items.Length)
                {
                    Array.Resize(ref this.items, this.items.Length * 2);
                }

                int index = this.Count++;
                this.items[index] = node;
                while (index > 0)
                {
                    int parent = (index - 1) >> 1;
                    if (Compare(this.items[parent], this.items[index]) <= 0)
                    {
                        break;
                    }
                    Node temp = this.items[parent];
                    this.items[parent] = this.items[index];
                    this.items[index] = temp;
                    index = parent;
                }
            }

            public Node Pop()
            {
                Node result = this.items[0];
                this.Count--;
                if (this.Count > 0)
                {
                    this.items[0] = this.items[this.Count];
                    int index = 0;
                    while (true)
                    {
                        int left = (index << 1) + 1;
                        if (left >= this.Count)
                        {
                            break;
                        }
                        int right = left + 1;
                        int smallest = left;
                        if (right < this.Count && Compare(this.items[right], this.items[left]) < 0)
                        {
                            smallest = right;
                        }
                        if (Compare(this.items[index], this.items[smallest]) <= 0)
                        {
                            break;
                        }
                        Node temp = this.items[index];
                        this.items[index] = this.items[smallest];
                        this.items[smallest] = temp;
                        index = smallest;
                    }
                }
                return result;
            }

            private static int Compare(Node a, Node b)
            {
                if (a.Total != b.Total)
                {
                    return a.Total < b.Total ? -1 : 1;
                }
                if (a.Value != b.Value)
                {
                    return a.Value < b.Value ? -1 : 1;
                }
                return 0;
            }
        }

        private sealed class Vp8lBitWriter
        {
            private readonly MemoryStream stream = new MemoryStream();
            private ulong buffer;
            private int bitCount;

            public void PutBits(uint value, int count)
            {
                if (count <= 0)
                {
                    return;
                }

                if (count < 32)
                {
                    value &= (uint)((1UL << count) - 1);
                }

                this.buffer |= (ulong)value << this.bitCount;
                this.bitCount += count;

                while (this.bitCount >= 8)
                {
                    this.stream.WriteByte((byte)this.buffer);
                    this.buffer >>= 8;
                    this.bitCount -= 8;
                }
            }

            public byte[] Finish()
            {
                if (this.bitCount > 0)
                {
                    this.stream.WriteByte((byte)this.buffer);
                    this.buffer = 0;
                    this.bitCount = 0;
                }

                return this.stream.ToArray();
            }
        }
    }
}
