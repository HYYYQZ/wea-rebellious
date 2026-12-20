using System.Text;
using System.Xml;

namespace Wea.Notification;

// Pure, bounded ToastGeneric markup builder. It does not show a toast,
// create an app identity, read device data or authorize its caller. The
// returned XML is sensitive notification data and must never be logged.
public static class ToastMarkup
{
    public static string Create(NotificationEvent notification, Uri? localLogo = null)
    {
        ArgumentNullException.ThrowIfNull(notification);
        Validate(notification.AppName, 255, nameof(notification.AppName));
        Validate(notification.Title, 512, nameof(notification.Title));
        Validate(notification.Text, 4096, nameof(notification.Text));
        var builder = new StringBuilder();
        var settings = new XmlWriterSettings { OmitXmlDeclaration = true, ConformanceLevel = ConformanceLevel.Document, NewLineHandling = NewLineHandling.Entitize, CheckCharacters = true };
        using (var writer = XmlWriter.Create(builder, settings))
        {
            writer.WriteStartElement("toast");
            writer.WriteStartElement("visual");
            writer.WriteStartElement("binding");
            writer.WriteAttributeString("template", "ToastGeneric");
            // Windows uses the first top-level text node as the native title.
            // The sender icon is sufficient; do not repeat the Android label.
            WriteText(writer, string.IsNullOrWhiteSpace(notification.Title) ? "手机通知" : notification.Title, 1);
            if (!string.IsNullOrWhiteSpace(notification.Text))
                WriteText(writer, notification.Text, 2);
            if (localLogo is { IsAbsoluteUri: true, IsFile: true, IsUnc: false } && localLogo.Host.Length == 0)
            {
                writer.WriteStartElement("image");
                writer.WriteAttributeString("placement", "appLogoOverride");
                writer.WriteAttributeString("src", localLogo.AbsoluteUri);
                writer.WriteEndElement();
            }
            writer.WriteEndElement(); writer.WriteEndElement(); writer.WriteEndElement();
        }
        return builder.ToString();
    }
    private static void Validate(string? value, int maximum, string name)
    {
        if (value is null || value.Length > maximum) throw new ArgumentException("Invalid notification text", name);
    }
    private static void WriteText(XmlWriter writer, string value, int maxLines)
    {
        writer.WriteStartElement("text");
        writer.WriteAttributeString("hint-maxLines", XmlConvert.ToString(maxLines));
        // JSON can legally contain controls that XML 1.0 cannot represent.
        // Replace invalid code units; retain valid supplementary-plane pairs.
        var safe = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i+1])) { safe.Append(c).Append(value[++i]); continue; }
            safe.Append(XmlConvert.IsXmlChar(c) ? c : '\uFFFD');
        }
        writer.WriteString(safe.ToString());
        writer.WriteEndElement();
    }
}
