using System;
using WzComparerR2.WzLib;

namespace WzComparerR2.UnityLib.Classic
{
    /// <summary>
    /// 一個 WZ-like 的 Canvas 節點值：代表「某個 Unity 資產路徑上的圖片」，
    /// PNG 於第一次使用時才解碼（等同傳統 WZ 的 <c>Wz_Png</c>）。
    /// <para>
    /// 繼承 <see cref="Wz_Png"/> 讓只認得 WZ 型別的既有程式（MapRender、預覽工具等）
    /// 也能直接使用：圖片由 <see cref="Wz_Png.PngDataProvider"/> 提供，
    /// <see cref="Wz_Png.ExtractPng(int)"/> 會解碼這份 PNG 而不讀 WZ 資料流。
    /// </para>
    /// </summary>
    public sealed class UnityCanvas : Wz_Png, IWzPngSource
    {
        private readonly ClassicWzSource source;
        private readonly object syncRoot = new object();
        private byte[] png;
        private long pngGeneration = -1;

        public UnityCanvas(ClassicWzSource source, string path)
            : base(0, 0, 0, Wz_TextureFormat.ARGB8888, 0, 0, 0, 0, null)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }
            if (path == null)
            {
                throw new ArgumentNullException(nameof(path));
            }
            this.source = source;
            this.Path = path;
            this.PngDataProvider = this.GetPng;
        }

        /// <summary>邏輯路徑，如 <c>Character/00002000/stand1/0/body</c>。</summary>
        public string Path { get; private set; }

        /// <summary>取得（並快取）PNG bytes；查無對應圖片時回 null。</summary>
        public byte[] GetPng()
        {
            long generation = this.source.LocaleGeneration;
            byte[] cached = this.png;
            if (cached != null && this.pngGeneration == generation)
            {
                return cached;
            }
            lock (this.syncRoot)
            {
                if (this.png == null || this.pngGeneration != generation)
                {
                    // 語系切換後同一個 Canvas 可能對應到不同地域的圖，必須重新解碼。
                    this.png = this.source.GetImage(this.Path);
                    this.pngGeneration = generation;
                }
                return this.png;
            }
        }

        /// <summary>
        /// 以 <see cref="ClassicWzSource.GetImageInfo"/> 低成本填入尺寸與簽章（不解碼 atlas、不編碼 PNG）。
        /// <see cref="Wz_Png.DataLength"/> 為簽章摺疊後的 31 位元值（非 0）；查無圖時三者皆為 0，與空圖一致。
        /// 需要真實像素或 PNG 時仍使用 <see cref="GetPng"/>。
        /// </summary>
        protected override bool TryFillExternalInfo()
        {
            UnityImageInfo info;
            if (!this.source.GetImageInfo(this.Path, out info))
            {
                return false;
            }
            long signature = info.Signature;
            int length = (int)((signature ^ (signature >> 32)) & 0x7FFFFFFF);
            this.Width = info.Width;
            this.Height = info.Height;
            this.DataLength = length == 0 ? 1 : length;
            return true;
        }

        byte[] IWzPngSource.GetPngData()
        {
            return this.GetPng();
        }

        public override string ToString()
        {
            return "canvas " + this.Path;
        }
    }
}
