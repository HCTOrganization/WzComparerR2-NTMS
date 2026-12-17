using System;
using System.Security.Cryptography;

namespace WzComparerR2.UnityLib.Unity
{
    /// <summary>
    /// 把 GUPS Addressable Shield 加密的 bundle 當成一般 UnityFS 來隨機讀取的包裝。
    /// v3.0.1 起的客戶端會以這個格式出貨 Addressables 的 bundle。未加密
    /// （開頭已是 <c>UnityFS\0</c>）的 bundle 會照原樣素通，所以舊客戶端仍可開啟。
    /// <para>
    /// 檔案配置：
    /// <code>
    /// 0        magic = A4 AC EF 29
    /// 4        a : u32 LE  加密頭區段的明文長度（0 &lt;= a &lt;= 4096）
    /// 8        b : u32 LE  密文長度 = a 向上對齊到 16 的倍數（PKCS7）
    /// 12       b bytes     AES-256-CBC 密文（PKCS7）；解密後剛好 a bytes
    /// 12+b     32 bytes    AES 金鑰（明文存放，每個 bundle 各異）
    /// 12+b+32  16 bytes    AES IV（明文存放）
    /// 12+b+48  32 bytes    防竄改區塊（不屬於 UnityFS bundle）
    /// 12+b+80  N bytes     原始 UnityFS bundle 的其餘部分（未更動的素通區）
    /// </code>
    /// 金鑰與 IV 就放在 bundle 內，因此不需要任何外部祕密。解密後的影像是
    /// 「明文頭（a bytes）」接上「從 12+b+80 開始的素通區」，長度等於 UnityFS header
    /// 的 size 欄位。即使是大型 bundle，也只會把最前面（最多 4096）bytes 讀進記憶體。
    /// 原始內容 &lt;= 4096 bytes 的 bundle 則整個都在頭區，沒有素通區。
    /// </para>
    /// </summary>
    public sealed class ShieldDataStream : IUnityDataStream
    {
        /// <summary>GUPS Addressable Shield 的魔數（小端 <c>0x29EFACA4</c>）。</summary>
        private static readonly byte[] ShieldMagic = new byte[] { 0xA4, 0xAC, 0xEF, 0x29 };

        /// <summary>素通區單次讀取的上限。</summary>
        private const int MaxPassthroughRead = 1024 * 1024 * 1024;

        /// <summary>會被加密的明文頭區段最大長度（與插件一致）。</summary>
        private const int MaxPlainHeadSize = 4096;

        /// <summary>素通區開頭（金鑰/IV 之後）的防竄改區塊大小，不屬於 UnityFS bundle。</summary>
        private const int TamperBlockSize = 32;

        private readonly IUnityDataStream inner;
        private readonly bool ownsInner;

        /// <summary>解密後明文影像的總長度（= a + 素通區長度）。</summary>
        private readonly long length;

        /// <summary>解密出來的頭區（長度 a）。</summary>
        private readonly byte[] plainHead;

        /// <summary>素通區在原始檔案上的起始絕對 offset（= 12 + b + 48 + 32）。</summary>
        private readonly long tailFileOffset;

        private ShieldDataStream(IUnityDataStream inner, bool ownsInner, byte[] plainHead, long tailFileOffset, long length)
        {
            this.inner = inner;
            this.ownsInner = ownsInner;
            this.plainHead = plainHead;
            this.tailFileOffset = tailFileOffset;
            this.length = length;
        }

        /// <summary>
        /// 若來源為 Shield 加密則回傳解密包裝，否則原樣回傳 <paramref name="inner"/>。
        /// </summary>
        public static IUnityDataStream Wrap(IUnityDataStream inner, bool ownsInner = true)
        {
            if (inner == null)
            {
                throw new ArgumentNullException(nameof(inner));
            }

            if (inner.Length < 4)
            {
                return inner;
            }
            byte[] magic = new byte[4];
            inner.ReadAt(0, magic, 0, 4);
            if (!IsShieldMagic(magic))
            {
                return inner;
            }

            try
            {
                return Build(inner, ownsInner);
            }
            catch
            {
                if (ownsInner)
                {
                    inner.Dispose();
                }
                throw;
            }
        }

        private static bool IsShieldMagic(byte[] head)
        {
            return head.Length >= 4
                && head[0] == ShieldMagic[0]
                && head[1] == ShieldMagic[1]
                && head[2] == ShieldMagic[2]
                && head[3] == ShieldMagic[3];
        }

        private static IUnityDataStream Build(IUnityDataStream inner, bool ownsInner)
        {
            long fileLength = inner.Length;

            byte[] header = new byte[12];
            inner.ReadAt(0, header, 0, 12);
            long a = ReadUInt32LE(header, 4);
            long b = ReadUInt32LE(header, 8);

            if (a < 0 || a > MaxPlainHeadSize)
            {
                throw new UnityException("Shield: 明文頭長度不正確: " + a);
            }
            // b 必須是 a 向上對齊到 16 的倍數（PKCS7 一定會補一塊）。
            long expectedB = a + (16 - (a % 16));
            if (b != expectedB)
            {
                throw new UnityException(string.Format(
                    "Shield: 密文長度與明文長度矛盾: a={0}, b={1}", a, b));
            }

            long cipherStart = 12;
            long keyStart = cipherStart + b;
            // 素通區在 金鑰(32) + IV(16) + 32 bytes 防竄改區塊之後開始。
            long tailStart = keyStart + 48 + TamperBlockSize;
            if (tailStart > fileLength)
            {
                throw new UnityException(string.Format(
                    "Shield: header 超過檔案長度: tailStart={0}, length={1}", tailStart, fileLength));
            }

            byte[] cipher = new byte[b];
            inner.ReadAt(cipherStart, cipher, 0, (int)b);
            byte[] key = new byte[32];
            byte[] iv = new byte[16];
            inner.ReadAt(keyStart, key, 0, 32);
            inner.ReadAt(keyStart + 32, iv, 0, 16);

            byte[] plainHead = DecryptHead(cipher, key, iv, (int)a);

            // 素通區 [tailStart, fileLength)：原始 UnityFS 從 offset a 之後、未更動的位元組。
            long passthrough = fileLength - tailStart;
            long length = a + passthrough;
            return new ShieldDataStream(inner, ownsInner, plainHead, tailStart, length);
        }

        private static byte[] DecryptHead(byte[] cipher, byte[] key, byte[] iv, int plainLength)
        {
            using (Aes aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = key;
                aes.IV = iv;
                using (ICryptoTransform dec = aes.CreateDecryptor())
                {
                    byte[] plain = dec.TransformFinalBlock(cipher, 0, cipher.Length);
                    if (plain.Length != plainLength)
                    {
                        throw new UnityException(string.Format(
                            "Shield: 解密後長度不一致: {0} != {1}", plain.Length, plainLength));
                    }
                    return plain;
                }
            }
        }

        private static long ReadUInt32LE(byte[] buffer, int offset)
        {
            return (uint)(buffer[offset]
                | (buffer[offset + 1] << 8)
                | (buffer[offset + 2] << 16)
                | (buffer[offset + 3] << 24));
        }

        public long Length
        {
            get { return this.length; }
        }

        public void ReadAt(long offset, byte[] buffer, int bufferOffset, int count)
        {
            if (offset < 0 || count < 0 || offset > this.length - count)
            {
                throw new UnityException(string.Format(
                    "Shield 讀取越界: offset={0}, count={1}, length={2}", offset, count, this.length));
            }
            if (count > MaxPassthroughRead)
            {
                throw new UnityException("Shield: 單次讀取超過上限: " + count);
            }

            int headLength = this.plainHead.Length;
            int written = 0;

            // 與解密頭區 [0, headLength) 重疊的部分。
            if (offset < headLength)
            {
                int fromHead = (int)Math.Min(count, headLength - offset);
                Buffer.BlockCopy(this.plainHead, (int)offset, buffer, bufferOffset, fromHead);
                written += fromHead;
                offset += fromHead;
            }

            // 其餘來自原始檔案的素通區。
            if (written < count)
            {
                long tailRelative = offset - headLength;
                long fileOffset = this.tailFileOffset + tailRelative;
                this.inner.ReadAt(fileOffset, buffer, bufferOffset + written, count - written);
            }
        }

        public void Dispose()
        {
            if (this.ownsInner)
            {
                this.inner.Dispose();
            }
        }
    }
}
