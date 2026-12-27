using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace EveDealer.Desktop.Views;

internal static class InventionScreenshot
{
    internal static BitmapSource? Image(IDataObject? data)
    {
        if(data==null)return null;
        if(data.GetDataPresent(DataFormats.Bitmap) && data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
            return bitmap;
        foreach(var format in new[]{"PNG","image/png"})
        {
            if(!data.GetDataPresent(format,false) || data.GetData(format,false) is not Stream stream)continue;
            if(!stream.CanSeek || stream.Length>50_000_000)throw new InvalidDataException();
            stream.Position=0;
            return System.Windows.Media.Imaging.BitmapFrame.Create(stream,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnDemand);
        }
        return null;
    }

    internal readonly record struct Quote(decimal Rate,decimal Jcb,string? SourceName,decimal Total);

    internal static Task<Quote> RecognizeAsync(BitmapSource source)
    {
        if((long)source.PixelWidth*source.PixelHeight>36_000_000 || Math.Max(source.PixelWidth,source.PixelHeight)>OcrEngine.MaxImageDimension)
            throw new InvalidDataException("图片过大，请只截取完整的费用浮窗。");
        var image=source.IsFrozen ? source : (BitmapSource)source.GetCurrentValueAsFrozen();
        return Task.Run(async ()=>
        {
            var lang=OcrEngine.AvailableRecognizerLanguages.FirstOrDefault(l=>
                l.LanguageTag.StartsWith("zh-Hans",StringComparison.OrdinalIgnoreCase) || l.LanguageTag=="zh-CN");
            var engine=lang==null?null:OcrEngine.TryCreateFromLanguage(lang);
            if(engine==null)throw new InvalidDataException("请安装 Windows 简体中文文字识别组件后重试。");
            // Clipboard bitmaps can have an all-zero alpha channel.
            var rgb=new FormatConvertedBitmap(image,PixelFormats.Bgr32,null,0);
            var pixels=new byte[checked(rgb.PixelWidth*rgb.PixelHeight*4)];
            rgb.CopyPixels(pixels,rgb.PixelWidth*4,0);
            using var buffer=new DataWriter();
            buffer.WriteBytes(pixels);
            using var bmp=SoftwareBitmap.CreateCopyFromBuffer(buffer.DetachBuffer(),BitmapPixelFormat.Bgra8,
                rgb.PixelWidth,rgb.PixelHeight,BitmapAlphaMode.Ignore);
            var result=await engine.RecognizeAsync(bmp);
            return Parse(result.Lines.Where(l=>l.Words.Count>0).Select(l=>new Line(
                Regex.Replace(l.Text.Normalize(NormalizationForm.FormKC),@"\s+",""),
                l.Words[0].BoundingRect.X,l.Words[^1].BoundingRect.Right,
                l.Words.Average(w=>w.BoundingRect.Y+w.BoundingRect.Height/2),l.Words.Max(w=>w.BoundingRect.Height))).ToArray());
        });
    }

    internal readonly record struct Line(string Text,double X,double Right,double Y,double Height);

    internal static Quote Parse(Line[] lines)
    {
        var heading=lines.Single(l=>l.Text.Contains("基础项目成本") && l.Text.Contains("JCB"));
        var h=heading.Height;
        var labels=lines.Where(l=>Math.Abs(l.X-heading.X)<3*h && l.Y>heading.Y-4*h && l.Y<heading.Y+40*h).ToArray();
        double Row(string key)=>labels.Single(l=>l.Text.Contains(key)).Y;
        var right=lines.Where(l=>l.X>heading.Right && l.X<heading.X+40*h).ToArray();
        string At(double y,string pattern)=>right.Single(l=>Math.Abs(l.Y-y)<h*.72 && Regex.IsMatch(l.Text,pattern)).Text;
        static decimal Number(string s)=>decimal.Parse(Regex.Replace(s,@"[^0-9.]",""),CultureInfo.InvariantCulture);
        decimal Amount(double y)=>Number(At(y,@"^(?:[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+)星币?$"));
        var sci=Row("星系成本指数");
        var tax=Row("税总额");
        var total=labels.Single(l=>l.Y>tax && l.Y<tax+5*h && l.Text.EndsWith("目总费用")).Y;
        At(heading.Y,@"^2(?:\.0+)?%EIV$");
        var shown=Number(At(sci,@"^[0-9]{1,3}\.[0-9]{2}%JCB$"));
        var jcb=Amount(heading.Y);
        var system=Amount(sci);
        var gross=Amount(Row("总计毛成本"));
        var fee=Amount(total);
        if(jcb<=0 || system<=0 || system>jcb || gross<=0 || gross>system || gross+Amount(tax)!=fee ||
            Math.Abs(Amount(Row("预估物品价值"))*.02m-jcb)>1 || shown>100 || Math.Abs(jcb*shown/100m-system)>jcb*.00005m+1)
            throw new InvalidDataException("截图费用无法核对，请重新截取完整的单次发明费用明细。");
        // The cost popup often hides the output, but leaves the source blueprint title visible.
        var titles=lines.Where(l=>l.X<heading.X && l.Y<heading.Y+3*h).Select(l=>l.Text.TrimEnd('*'))
            .Where(t=>t.Length>2 && t.EndsWith("蓝图",StringComparison.Ordinal)).Distinct().Take(2).ToArray();
        return new(decimal.Round(100m*system/jcb,10),jcb,titles.Length==1 ? titles[0] : null,fee);
    }
}
