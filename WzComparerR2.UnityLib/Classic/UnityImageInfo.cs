namespace WzComparerR2.UnityLib.Classic
{
    /// <summary>
    /// 不解碼 atlas 貼圖就能取得的圖片資訊：最終輸出尺寸與簽章。
    /// <para>
    /// <see cref="Signature"/> 為裁切後 RGBA 像素（含寬高）的雜湊：像素相同即相同，
    /// 與 bundle 封裝方式無關，因此可跨版本穩定比較。
    /// </para>
    /// </summary>
    public struct UnityImageInfo
    {
        public UnityImageInfo(int width, int height, long signature)
        {
            this.Width = width;
            this.Height = height;
            this.Signature = signature;
        }

        /// <summary>輸出圖片寬度（與實際渲染出的 PNG 一致）。</summary>
        public int Width { get; private set; }

        /// <summary>輸出圖片高度（與實際渲染出的 PNG 一致）。</summary>
        public int Height { get; private set; }

        /// <summary>廉價的內容簽章（FNV-1a 64），不讀取像素。</summary>
        public long Signature { get; private set; }
    }
}
