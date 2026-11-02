using Serilog.Events;

namespace Xtrem.Logging;

/// <summary>
/// Tampon des dernières actions, joint aux WARN/ERROR/FATAL.
/// Une entrée = heure + code d'événement + MODÈLE du message. Jamais les valeurs, quel que soit leur type
/// (nombre, booléen, texte copié, titre, chemin, saisie…) : un modèle ne contient que les noms des champs, {Nom}
/// (rule logs.md ; module 1.4.3).
/// </summary>
internal sealed class BreadcrumbTrail
{
    public const int Max = 20;
    private const int MaxLength = 200;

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
    /// Modèle du message : le texte fixe tel quel, chaque champ sous la forme {Nom}, sans sa valeur, son format ni son
    /// alignement (ex. « Scanners trouvés : {Count} en {DurationMs} ms »). Aucune valeur n'est rendue, même un nombre.
    /// </summary>
    internal static string Render(LogEvent logEvent)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var token in logEvent.MessageTemplate.Tokens)
        {
            if (token is Serilog.Parsing.PropertyToken property)
                sb.Append('{').Append(property.PropertyName).Append('}');
            else
                sb.Append(token.ToString());
        }

        return sb.ToString().Replace('\r', ' ').Replace('\n', ' ');
    }

    public string[] Snapshot()
    {
        lock (_gate)
            return _items.ToArray();
    }
}
