using System.IO;
using System.Windows.Media.Imaging;
using ZXing;
using ZXing.Common;

namespace Observer.Desktop;

/// <summary>
/// 主钱包导入窗的二维码私钥识别：本地解码，不联网。
/// 识别结果只会回填到私钥输入框（SecureString），不在本类中留存。
/// </summary>
public static class QrKeyDecoder
{
    /// <summary>从图片文件解码二维码文本；失败返回 null。</summary>
    public static string? TryDecodeFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            return TryDecode(image);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException) { return null; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>从剪贴板图像解码二维码文本；失败返回 null。</summary>
    public static string? TryDecodeClipboard()
    {
        try
        {
            if (!System.Windows.Clipboard.ContainsImage()) return null;
            if (System.Windows.Clipboard.GetDataObject()!.GetData(System.Windows.DataFormats.Bitmap)
                is not System.Windows.Media.Imaging.BitmapSource source) return null;
            return TryDecode(source);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>解码任意 WPF 位图中的二维码；失败返回 null。TryHarder 覆盖截图缩放与低对比场景。</summary>
    public static string? TryDecode(BitmapSource image)
    {
        ArgumentNullException.ThrowIfNull(image);
        try
        {
            var converted = image.Format == System.Windows.Media.PixelFormats.Bgra32
                ? image : new FormatConvertedBitmap(image, System.Windows.Media.PixelFormats.Bgra32, null, 0);
            var width = converted.PixelWidth; var height = converted.PixelHeight;
            var pixels = new byte[checked(width * height * 4)];
            converted.CopyPixels(pixels, width * 4, 0);
            var source = new RGBLuminanceSource(pixels, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);
            var reader = new ZXing.BarcodeReaderGeneric
            {
                AutoRotate = true,
                Options = new DecodingOptions { TryHarder = true, PossibleFormats = [BarcodeFormat.QR_CODE] }
            };
            return reader.Decode(source)?.Text;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>校验识别文本是合法 TRON 私钥（64 位十六进制，可带 0x 前缀），返回修剪后的原文。</summary>
    public static string? NormalizePrivateKeyText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        return value.Length == 64 && value.All(Uri.IsHexDigit) ? value : null;
    }
}
