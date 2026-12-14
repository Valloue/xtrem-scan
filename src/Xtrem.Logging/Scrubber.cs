using System.Text.RegularExpressions;
using Serilog.Events;
using Serilog.Formatting;

namespace Xtrem.Logging;

/// <summary>
/// Retire de tout texte écrit : la racine des sources (→ <c>&lt;src&gt;</c>), tout chemin absolu Windows
/// (→ <c>&lt;chemin&gt;</c>, module 1.4.7), les valeurs de secrets (<c>token=…</c>, <c>Bearer …</c>) et les e-mails.
/// S'applique au rendu final : message, propriétés et exceptions (stack traces comprises), dans le <c>.txt</c> et le
/// <c>.clef</c>, donc aussi dans la télémétrie (qui envoie le <c>.clef</c> tel qu'écrit).
/// </summary>
/// <remarks>
/// Chemin absolu = lettre de lecteur (<c>D:\…</c>, <c>D:/…</c>), partage réseau (<c>\\serveur\partage\…</c>) ou
/// chemin de périphérique (<c>\\?\…</c>, <c>\\.\…</c>), qu'il soit sous le profil ou non. Rien n'en reste : ni dossier,
/// ni nom de fichier, ni extension (un nom de document ou de client ne doit pas partir). Restent intacts : la racine
/// des sources déjà remplacée par <c>&lt;src&gt;</c> (remplacement fait avant), les chemins sources déterministes
/// <c>/_/…</c>, les URL (<c>https://…</c> : « // » après « : »), les chemins relatifs (<c>%LOCALAPPDATA%\…</c>,
/// <c>HKCU\Software\…</c>), et ce qui suit le chemin : <c>:line 12</c> (le « : » est interdit dans un nom Windows),
/// l'apostrophe fermante d'un message .NET (<c>'D:\…' is denied</c>). Un chemin est reconnu aussi juste après un
/// échappement JSON (<c>\n</c>, <c>\t</c>, <c>\r\n</c>, <c>\u0001</c> dans le <c>.clef</c>) ou collé à un mot,
/// jamais sur le dernier chiffre d'un échappement <c>\u001B</c> en JSON. En JSON, un partage ou un chemin de
/// périphérique commence à toute suite paire d'au moins quatre antislashs : un fragment JSON journalisé
/// (<c>{"p":"\\\\srv\\x"}</c>, une ou plusieurs fois échappé) est masqué comme un lecteur.
/// Le chemin s'étend jusqu'au premier caractère interdit dans un nom Windows (<c>" &lt; &gt; | ? * :</c>), un
/// caractère de contrôle, pour un chemin ouvert par une apostrophe la dernière apostrophe suivie d'un blanc ou d'une
/// ponctuation (ailleurs, l'apostrophe est un caractère du nom : « Jones'\ »), <c> {"</c> (propriétés du
/// <c>.txt</c>), <c> (Parameter 'nom')</c> qui finit le texte, la ligne ou la valeur JSON (fin d'une ArgumentException ; ailleurs
/// c'est du nom), le début d'un autre chemin, ou un blanc suivi d'un mot terminé par « : » (<c>https:</c>, autre
/// lecteur) ou d'une antislash : les espaces y sont gardés (<c>D:\Clients\Dupont SA\…</c>), quitte à masquer le texte
/// qui suit un chemin non cité. Motifs linéaires (alternatives exclusives, groupes atomiques, un seul blanc regardé à
/// la fois) : pas de retour arrière catastrophique.
/// </remarks>
public sealed class Scrubber
{
    /// <summary>Texte mis à la place d'un chemin absolu Windows.</summary>
    public const string PathMarker = "<chemin>";

    // Briques des motifs. B1 = une antislash du texte brut ; B2 = antislash échappée en JSON (« \\ » dans le texte).
    private const string B1 = @"\\";
    private const string B2 = @"\\\\";

    // Fin de chemin : caractères interdits dans un nom Windows (hors séparateurs) et caractères de contrôle.
    private const string Stop = @"""<>|?*:\x00-\x1F";

    // Fin du message d'une ArgumentException .NET (« The path '…' is not of a legal form. (Parameter 'path') ») : le
    // chemin s'arrête avant, et l'apostrophe qui le ferme est cherchée avant elle (la raison reste lisible). Seulement
    // sous la forme exacte de .NET : nom de paramètre (identifiant, 100 caractères au plus : coût borné), puis « ') »
    // qui finit le texte, la ligne ou la valeur JSON. Ailleurs (« D:\Dossier (Parameter 'x')\y.pdf »), espace,
    // parenthèses et apostrophe sont permis dans un nom Windows : ils restent du chemin. Des « ) » peuvent suivre
    // (message d'une AggregateException : « (… (Parameter 'path')) »).
    private const string ParamName = @" \(Parameter '[A-Za-z0-9_]{1,100}'\)";
    private const string ParamTail = ParamName + @"(?=\)*[ \t]*(?:$|[\r\n""]|\{""))";
    // En JSON : fin de ligne échappée (« \r », « \n ») ou guillemet échappé (fin d'une valeur d'un fragment) aussi. Une
    // paire « \\ » qui suit est un séparateur : le nom continue.
    private const string JsonParamTail = ParamName + @"(?=\)*[ \t]*(?:$|[\r\n""]|\\[rn""]))";

    // Apostrophe fermante d'un message .NET (« 'D:\x.pdf' is denied », « 'D:\x.pdf'. ») : elle n'est pas du chemin.
    // Candidate = apostrophe suivie d'un blanc, d'une ponctuation, d'un guillemet ou de la fin ; en JSON aussi d'une
    // antislash seule (échappement « \r\n », « \" »), jamais d'une paire (« Jones'\\x » : séparateur, le nom continue).
    // Ne sert qu'à un chemin ouvert par une apostrophe. Seule la DERNIÈRE candidate avant la fin du chemin ferme (« 'D:\Dossier d' Anne\x.pdf' is denied » : l'apostrophe
    // de « d' » est gardée dans le chemin). La recherche de la suivante s'arrête où le chemin s'arrêterait de toute façon
    // (caractère interdit, contrôle, échappement JSON, fin d'ArgumentException) : coût borné par la distance à la
    // candidate suivante. Une apostrophe suivie directement de la fin d'une ArgumentException ferme toujours
    // (« 'D:\x.pdf' (Parameter 'p') » : l'apostrophe reste hors du chemin).
    private const string RawCloseNext = @"(?:[\s.,;)\]""]|$)";
    private const string RawCandidate = "'" + RawCloseNext;
    private const string RawClosing = "(?:'(?=" + ParamTail + ")|"
        + RawCandidate + "(?!(?>(?:(?!" + ParamTail + ")[^'" + Stop + "]|'(?!" + RawCloseNext + "))*)" + RawCandidate + "))";
    private const string JsonCloseNext = @"(?:[\s.,;)\]""]|\\(?!\\)|$)";
    private const string JsonCandidate = "'" + JsonCloseNext;
    private const string JsonClosing = "(?:'(?=" + JsonParamTail + ")|"
        + JsonCandidate + "(?!(?>(?:" + B2 + "|(?!" + JsonParamTail + @")[^'\\" + Stop + "]|'(?!" + JsonCloseNext + "))*)" + JsonCandidate + "))";

    // Lettre de lecteur : jamais juste après une antislash (lettre d'un échappement JSON : « \n », « \t »). Elle peut
    // suivre une lettre ou un chiffre (« Liste :\nD:\… » dans le .clef, « voirC:\… », « .pdfE:\… ») : la forme « / »
    // exige alors un seul « / » (« https:// », « file:/// » restent des URL).
    private const string Drive = @"(?<!\\)[A-Za-z]:";
    // En JSON, jamais non plus le 4e chiffre d'un échappement « \uXXXX » : « \u001B:\\… » (caractère de contrôle suivi
    // de « :\ ») n'a pas de lecteur, et « \u001<chemin> » ne serait plus du JSON. L'antislash du « \u » ouvre un
    // échappement si elle suit un nombre pair d'antislashs (zéro compris) ; « \\uABCD:\\… » (dossier « uABC » collé à
    // un lecteur) reste un lecteur. Le texte brut (.txt) n'a pas cette exclusion : « \u » y est un dossier.
    private const string JsonDriveLetter = @"(?<!\\)(?<!(?<!\\)(?:\\\\)*\\u[0-9A-Fa-f]{3})[A-Za-z]:";
    private const string OneSlash = "/(?!/)";

    // Suite paire d'antislashs d'au moins deux paires : début d'un partage ou d'un chemin de périphérique en JSON, à tout
    // niveau d'échappement (4 dans le .clef, 8 pour un fragment JSON journalisé, 16 pour un fragment doublement échappé).
    // Atomique : une suite impaire (la dernière antislash échappe le caractère suivant) n'ouvre rien.
    private const string JsonShareRun = @"(?>(?:\\\\){2,})";
    private const string JsonPairs = @"(?>(?:\\\\)+)";

    // Débuts d'un chemin écrit en JSON (antislashs doublées : .clef, propriétés {Properties:j} du .txt).
    private const string JsonDrive = JsonDriveLetter + B2;                                           // D:\\…
    private const string JsonDevice = @"(?<!\\)" + JsonShareRun + "[?.]" + JsonPairs
        + "(?:[A-Za-z]:(?:" + JsonPairs + "|/))?";                                                   // \\\\?\\D:\\…
    // Partage JSON (antislash réelle doublée, donc au moins quatre dans le texte) : peut suivre un mot ou un échappement
    // (« \r\n\\\\serveur »), jamais une antislash (alignement des paires) ni « > » (« <src>\\X.cs »).
    private const string JsonUnc = @"(?<![\\>])" + JsonShareRun + @"(?=[^\\/\s" + Stop + "])";      // \\\\serveur\\…
    private const string SlashDrive = JsonDriveLetter + OneSlash;                                    // D:/… (JSON ; en brut : RawDrive)

    // Le chemin s'arrête aussi avant le début d'un autre chemin (« D:\a;E:\b », « D:\a.pdfE:\b »), et avant un blanc
    // suivi d'un mot qui finit par « : » (autre lecteur, « https: », « Raison: ») ou d'une antislash (autre partage) :
    // chaque chemin d'une ligne est masqué à part, une URL qui suit reste entière. Un seul blanc regardé à la fois.
    private const string NextStart = @"[A-Za-z]:(?:\\|/(?!/))|\s(?:[A-Za-z][A-Za-z0-9+.\-]*:|\\)";

    // Suite d'un chemin JSON : paires d'antislashs (séparateurs) ou caractère permis. Une antislash seule est un
    // échappement JSON (\" \r \n \t \u) : le chemin s'arrête avant, le JSON reste valide. Deux variantes : chemin
    // ouvert par une apostrophe (message .NET : il se ferme à la dernière apostrophe candidate), ou non (une apostrophe
    // y est un caractère du nom : « Jones' », « d' Anne »).
    private const string JsonBodyQuoted =
        "(?:" + B2 + "|(?!" + JsonClosing + "|" + NextStart + "|" + JsonParamTail + @")[^\\" + Stop + "])*";
    private const string JsonBody = "(?:" + B2 + "|(?!" + NextStart + "|" + JsonParamTail + @")[^\\" + Stop + "])*";

    // Débuts d'un chemin en texte brut (message en {Message:lj} et exceptions du .txt) : antislash simple.
    private const string RawDrive = Drive + "(?:" + B1 + @"(?!"")|" + OneSlash + ")";               // D:\… ou D:/…
    private const string RawDevice = @"(?<!\\)" + B1 + B1 + "[?.]" + B1 + "(?:[A-Za-z]:[\\\\/])?";   // \\?\D:\…, \\.\…
    // Partage brut : jamais collé à un mot, à une antislash ni à « > » : dans les morceaux JSON du .txt, « HKCU\\Software »
    // (une antislash échappée) ressemble à un partage brut.
    private const string RawUnc = @"(?<![A-Za-z0-9_\\>])" + B1 + B1 + @"(?=[^\\/\s" + Stop + "])";   // \\serveur\…

    // Suite d'un chemin brut : séparateurs \ et / mêlés (Path.Combine("D:/x", "y") = « D:/x\y »), espaces compris.
    private const string RawBodyQuoted =
        "(?:(?!" + RawClosing + "|" + NextStart + "|" + ParamTail + @"| \{"")[^" + Stop + "])*";
    private const string RawBody = "(?:(?!" + NextStart + "|" + ParamTail + @"| \{"")[^" + Stop + "])*";

    private const string AfterQuote = "(?<=')";
    private const string JsonStarts = "(?:" + JsonDrive + "|" + JsonDevice + "|" + JsonUnc + "|" + SlashDrive + ")";
    private const string JsonStartsInText = "(?:" + JsonDrive + "|" + JsonDevice + "|" + JsonUnc + ")";
    private const string RawStarts = "(?:" + RawDrive + "|" + RawDevice + "|" + RawUnc + ")";

    private const RegexOptions PathOptions = RegexOptions.Compiled | RegexOptions.CultureInvariant;

    // .clef : JSON seulement (une antislash seule n'y est jamais un séparateur : « C:\r » = « C: » + retour chariot).
    private static readonly Regex JsonPath = new(
        AfterQuote + JsonStarts + JsonBodyQuoted + "|" + JsonStarts + JsonBody, PathOptions);

    // .txt : texte brut et morceaux JSON ; à chaque position, la forme JSON (antislashs doublées) est essayée d'abord.
    private static readonly Regex TextPath = new(
        AfterQuote + JsonStartsInText + JsonBodyQuoted + "|" + JsonStartsInText + JsonBody
        + "|" + AfterQuote + RawStarts + RawBodyQuoted + "|" + RawStarts + RawBody, PathOptions);

    private static readonly Regex SecretPair = new(
        @"(?<name>password|passwd|pwd|secret|token|api[_-]?key|authorization)(?<sep>\\?""?\s*[=:]\s*\\?""?)(?<value>[^\s""\\,;&}]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BearerToken = new(
        @"Bearer\s+[A-Za-z0-9._~+/=-]{8,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Email = new(
        @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string[] _sourceRoots;

    public Scrubber(string? sourceRoot)
    {
        var roots = new List<string>();
        // Module 1.4.9 : une racine vide après TrimEnd (« \ », « / ») ou réduite à un disque (« C: ») est ignorée.
        // Vide, string.Replace levait une exception à chaque ligne, avalée par Serilog : plus aucun journal
        // (audit de XtremSSH, A-13) ; un disque entier remplacerait « C: » dans tout le texte.
        var trimmed = sourceRoot?.TrimEnd('\\', '/').Trim() ?? "";
        if (trimmed.Length > 2)
        {
            roots.Add(trimmed);
            roots.Add(trimmed.Replace("\\", "\\\\", StringComparison.Ordinal)); // forme JSON échappée
        }

        _sourceRoots = roots.ToArray();
    }

    /// <summary>Texte brut, éventuellement mêlé de JSON (le <c>.txt</c>).</summary>
    public string Scrub(string text) => Scrub(text, json: false);

    /// <param name="text">Texte rendu.</param>
    /// <param name="json">
    /// Vrai pour une ligne JSON (<c>.clef</c>) : seules les antislashs doublées y séparent un chemin, et le résultat
    /// reste du JSON valide. Faux : texte brut et morceaux JSON.
    /// </param>
    public string Scrub(string text, bool json)
    {
        // Racine des sources d'abord : « <src>\… » n'est plus un chemin absolu, fichier:ligne reste lisible.
        foreach (var root in _sourceRoots)
            text = text.Replace(root, "<src>", StringComparison.OrdinalIgnoreCase);

        text = (json ? JsonPath : TextPath).Replace(text, PathMarker);
        text = SecretPair.Replace(text, "${name}${sep}***");
        text = BearerToken.Replace(text, "Bearer ***");
        text = Email.Replace(text, "<email>");
        return text;
    }
}

/// <summary>Enveloppe un formateur et applique <see cref="Scrubber"/> au texte produit.</summary>
public sealed class ScrubbingTextFormatter : ITextFormatter
{
    private readonly ITextFormatter _inner;
    private readonly Scrubber _scrubber;
    private readonly bool _json;

    /// <param name="inner">Formateur d'origine.</param>
    /// <param name="scrubber">Masquage à appliquer.</param>
    /// <param name="json">Vrai si <paramref name="inner"/> écrit du JSON (le <c>.clef</c>) : voir <see cref="Scrubber.Scrub(string, bool)"/>.</param>
    public ScrubbingTextFormatter(ITextFormatter inner, Scrubber scrubber, bool json = false)
    {
        _inner = inner;
        _scrubber = scrubber;
        _json = json;
    }

    public void Format(LogEvent logEvent, TextWriter output)
    {
        var buffer = new StringWriter();
        _inner.Format(logEvent, buffer);
        output.Write(_scrubber.Scrub(buffer.ToString(), _json));
    }
}
