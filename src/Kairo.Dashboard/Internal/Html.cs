using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;

namespace Kairo.Dashboard.Internal;

/// <summary>
/// Builds an HTML page. <see cref="Text"/> encodes everything it writes, so values from storage
/// (job names, errors, payloads) can never become markup; <see cref="Raw"/> is for Kairo's own markup only.
/// </summary>
internal sealed class Html
{
    private readonly StringBuilder _builder = new StringBuilder(16 * 1024);

    public Html Raw(string markup)
    {
        _builder.Append(markup);
        return this;
    }

    public Html Text(string? text)
    {
        if (text is not null)
        {
            _builder.Append(HtmlEncoder.Default.Encode(text));
        }

        return this;
    }

    public Html Number(long value)
    {
        _builder.Append(value.ToString("N0", CultureInfo.InvariantCulture));
        return this;
    }

    /// <summary>A link; <paramref name="href"/> must already have its path and query values URL-encoded.</summary>
    public Html Link(string href, string text, string? cssClass = null)
    {
        Raw("<a href=\"").Text(href).Raw("\"");
        if (cssClass is not null)
        {
            Raw(" class=\"").Text(cssClass).Raw("\"");
        }

        return Raw(">").Text(text).Raw("</a>");
    }

    public Html Time(DateTimeOffset? time)
    {
        if (!time.HasValue)
        {
            return Raw("<span class=\"muted\">-</span>");
        }

        string iso = time.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        string shown = time.Value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return Raw("<time datetime=\"").Text(iso).Raw("\">").Text(shown).Raw("</time>");
    }

    public override string ToString()
    {
        return _builder.ToString();
    }
}
