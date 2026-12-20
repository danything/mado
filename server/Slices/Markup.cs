using System.Text.Encodings.Web;
using System.Text.Unicode;
using Microsoft.AspNetCore.Html;
using RazorSlices;

namespace Mado.Slices;

internal static class Markup
{
    /// <summary>日本語はそのまま書く(既定の HtmlEncoder は ASCII のほかを &amp;#x…; にする)。ページ(DI)と /ws/talos で同じものを使う</summary>
    public static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    /// <summary>
    /// 値があるときだけの属性(頭に空白を付ける)。Razor は data-* の属性を値が null でも書く(data-x="")ので、無いことを伝えたいものはこれで書く
    /// </summary>
    public static HtmlString Attr(string name, string? value) =>
        value is null ? HtmlString.Empty : new($" {name}=\"{Encoder.Encode(value)}\"");

    /// <summary>部品を HTML の文字列にする(/ws/talos で送る)</summary>
    public static async Task<string> Render(RazorSlice slice)
    {
        await using var w = new StringWriter();
        await slice.RenderAsync(w, Encoder);
        return w.ToString();
    }
}
