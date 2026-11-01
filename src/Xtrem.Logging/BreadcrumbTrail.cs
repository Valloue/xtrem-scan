using Serilog.Events;

namespace Xtrem.Logging;

/// <summary>
/// Tampon des dernières actions, joint aux WARN/ERROR/FATAL.
/// Une entrée = heure + code d'événement + MODÈLE du message. Jamais les valeurs
/// (texte copié, titre, chemin, saisie…) : un modèle ne contient que les noms des champs.
/// </summary>
internal sealed class BreadcrumbTrail
{
    public const int Max = 20;
    private const int MaxLength = 200;

    // Propriétés texte sans donnée utilisateur : seules celles-ci sont rendues en clair (les nombres et booléens le sont toujours).
    private static readonly HashSet<string> SafeText = new(StringComparer.Ordinal)
    {
        "LogModule", "LogFormat", "Page", "Os", "ShutdownReason", "MinimumLevel", "AbnormalExitLabel"
    };

    private readonly Queue<string> _items = new();
    private readonly object _gate = new();

    public void Record(LogEvent logEvent)
    {
        var code = logEvent.Properties.TryGetValue("EventCode", out var value) && value is ScalarValue { Value: string codeText }
            ? codeText
            : "-";

        var text = Render(logEvent);
        if (text.Length > MaxLength)
            text = text[..(MaxLength - 1)] + "…";

        var line = $"{logEvent.Timestamp:HH:mm:ss.fff} {code} {text}";
        lock (_gate)
        {
            _items.Enqueue(line);
            while (_items.Count > Max)
                _items.Dequeue();
        }
    }

    /// <summary>
    /// Message rendu : nombres, booléens et propriétés de la liste sûre sont remplacés par leur valeur ;
    /// toute autre propriété reste sous forme de gabarit {Nom} (jamais de texte saisi, titre ou chemin).
    /// </summary>
    private static string Render(LogEvent logEvent)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var token in logEvent.MessageTemplate.Tokens)
        {
            if (token is Serilog.Parsing.PropertyToken property)
            {
                if (logEvent.Properties.TryGetValue(property.PropertyName, out var value)
                    && value is ScalarValue { Value: { } raw }
                    && (raw is bool || raw is sbyte || raw is byte || raw is short || raw is ushort || raw is int || raw is uint
                        || raw is long || raw is ulong || raw is float || raw is double || raw is decimal
                        || (raw is string && SafeText.Contains(property.PropertyName))))
                {
                    sb.Append(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture));
                }
                else
                {
                    sb.Append('{').Append(property.PropertyName).Append('}');
                }
            }
            else
            {
                sb.Append(token.ToString());
            }
        }

        return sb.ToString().Replace('\r', ' ').Replace('\n', ' ');
    }

    public string[] Snapshot()
    {
        lock (_gate)
            return _items.ToArray();
    }
}
