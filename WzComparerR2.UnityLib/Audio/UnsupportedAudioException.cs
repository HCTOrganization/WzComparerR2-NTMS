using WzComparerR2.UnityLib.Unity;

namespace WzComparerR2.UnityLib.Audio
{
    /// <summary>
    /// 対応していないオーディオ（例: 埋め込み setup テーブルに無い FMOD Vorbis setup crc32）の
    /// デコードに失敗したときに投げます。呼び出し側はこれを捕捉して、クラッシュさせずに
    /// 「このサウンドは再生できない」と案内できます。
    /// </summary>
    public class UnsupportedAudioException : UnityException
    {
        public UnsupportedAudioException(string message)
            : base(message)
        {
        }
    }
}
