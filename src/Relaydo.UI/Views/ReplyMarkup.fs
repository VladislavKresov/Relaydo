namespace Relaydo.Views

open System
open System.Text.RegularExpressions

/// Text-only subset. Never resolve links, images, fonts or markup supplied by a peer.
module internal ReplyMarkup =
    type Style = Plain | Strong | Emphasis | StrongEmphasis | Code | Language
    type Span = { Heading: int; Style: Style; Text: string }

    let private inlinePattern =
        Regex(@"\x60(?<code>[^\x60\n]+)\x60|\*\*\*(?<both>[^*\n]+)\*\*\*|\*\*(?<bold>[^*\n]+)\*\*|__(?<bold>[^_\n]+)__|\*(?<italic>[^*\n]+)\*|\b_(?<italic>[^_\n]+)_\b", RegexOptions.NonBacktracking)

    let parse (input: string) =
        let lines = input.ReplaceLineEndings("\n").Split('\n')
        let spans = ResizeArray<Span>()
        let add level style (value: string) =
            if value.Length > 0 then spans.Add({ Heading = level; Style = style; Text = value })
        let mutable fence = ""
        let mutable first = true
        let mutable index = 0
        while index < lines.Length && spans.Count < 1024 do
            let line = lines[index]
            let left = line.TrimStart()
            if fence <> "" && left.TrimEnd() = fence then
                fence <- ""
            else
                if not first then add 0 Plain "\n"
                first <- false
                if fence <> "" then add 0 Code line
                elif left.StartsWith("```", StringComparison.Ordinal) || left.StartsWith("~~~", StringComparison.Ordinal) then
                    fence <- left.Substring(0, 3)
                    let language = left.Substring(3).Trim()
                    if language = "" then first <- true else add 0 Language language
                else
                    let count = left.Length - left.TrimStart('#').Length
                    let level, value =
                        if count >= 1 && count <= 6 && count < left.Length && Char.IsWhiteSpace left[count] then
                            count, left.Substring(count).Trim()
                        elif left.StartsWith("- ", StringComparison.Ordinal) || left.StartsWith("* ", StringComparison.Ordinal) then
                            0, "• " + left.Substring(2)
                        else 0, line
                    let mutable pos = 0
                    for m in inlinePattern.Matches(value) |> Seq.cast<Match> |> Seq.truncate 128 do
                        add level Plain (value.Substring(pos, m.Index - pos))
                        let name, kind =
                            if m.Groups["code"].Success then "code", Code
                            elif m.Groups["both"].Success then "both", StrongEmphasis
                            elif m.Groups["bold"].Success then "bold", Strong
                            else "italic", Emphasis
                        add level kind m.Groups[name].Value
                        pos <- m.Index + m.Length
                    add level Plain (value.Substring pos)
            index <- index + 1
        if index < lines.Length then add 0 Plain ("\n" + String.Join("\n", lines, index, lines.Length - index))
        spans
