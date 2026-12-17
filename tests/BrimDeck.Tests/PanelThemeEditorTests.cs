using System.Text.Json;
using BrimDeck.Core;

// Theme edits made on the settings page: drafts laid over a file, written into its text, seed color derivation,
// and saving a draft as a new theme in added order.
internal static class PanelThemeEditorTests
{
    internal static void Run(string root, Action<string, bool> check)
    {
        var dark = PanelThemes.BuiltIn(PanelThemes.Dark)!;
        var dracula = PanelThemes.BuiltIn("dracula")!;
        ThemeColor C(string text) => ThemeColor.Parse(text);
        string Folder(string name) { var folder = Path.Combine(root, name); Directory.CreateDirectory(folder); return folder; }

        // Drafts: overlay without mutating source, revert drops entry & bumps version, case-insensitive replacement.
        var draft = new PanelThemeDraft("dracula");
        draft.SetColor(dracula.File, "surface", C("#101010"));
        draft.SetApp(dracula.File, "claude", C("#AA5500"));
        draft.SetEffect(dracula.File, "shadowBlur", 30);
        var applied = PanelThemes.ApplyDraft(dracula.File, draft);
        var built = PanelThemes.Build("dracula", applied);
        check("Draft overlays a copy of the file and builds into the edited palette without mutating the source",
            applied.Colors!["surface"] == "#101010" && applied.Apps!["claude"] == "#AA5500" && applied.Effects!.ShadowBlur == 30
            && dracula.File.Colors!["surface"] == "#21222C" && dracula.File.Effects!.ShadowBlur is null
            && built.Surface == C("#101010") && built.Effects.ShadowBlur == 30 && built.WrittenApps["claude"] == C("#AA5500"));

        draft.SetColor(dracula.File, "surface", C("#21222C"));
        draft.SetEffect(dracula.File, "shadowOpacity", .4);
        int version = draft.Version;
        draft.SetApp(dracula.File, "claude", null);
        var cased = PanelThemes.Parse("""{ "id": "x", "colors": { "Surface": "#202020" } }""");
        var casedDraft = new PanelThemeDraft("x"); casedDraft.SetColor(cased, "surface", C("#303030"));
        var casedApplied = PanelThemes.ApplyDraft(cased, casedDraft);
        check("Reverting to file value or null drops the change and bumps version; differently cased keys are replaced",
            !draft.Colors.ContainsKey("surface") && !draft.Effects.ContainsKey("shadowOpacity") && !draft.Apps.ContainsKey("claude")
            && draft.Count == 1 && draft.Version > version
            && casedApplied.Colors!.Count == 1 && casedApplied.Colors["surface"] == "#303030");

        // Writing drafts back into JSON text while preserving comments, line endings and rejecting malformed JSON.
        var template = PanelThemes.FillTemplate("edited", PanelThemes.Resolve(dark));
        var templateFile = PanelThemes.Parse(template);
        var edits = new PanelThemeDraft("edited");
        edits.SetColor(templateFile, "accent", C("#FF00AA"));
        edits.SetColor(templateFile, "hairline", C("#30FFFFFF"));
        edits.SetApp(templateFile, "codex", C("#00FF00"));
        edits.SetEffect(templateFile, "scanlines", .05);
        var written = PanelThemes.WriteDraft(template, edits);
        var lines = template.Split('\n'); var writtenLines = written.Split('\n');
        var reread = PanelThemes.Build("edited", PanelThemes.Parse(written));
        var expected = PanelThemes.Build("edited", PanelThemes.ApplyDraft(templateFile, edits));
        check("WriteDraft edits only changed lines, preserves comments, and reads back identically to ApplyDraft",
            lines.Length == writtenLines.Length && lines.Zip(writtenLines).Count(pair => pair.First != pair.Second) == 4
            && written.Contains("// BrimDeck", StringComparison.Ordinal)
            && reread.WrittenColors.All(pair => expected.WrittenColors[pair.Key] == pair.Value)
            && reread.WrittenApps.All(pair => expected.WrittenApps[pair.Key] == pair.Value)
            && PanelThemes.EffectKeys.All(key => PanelThemes.Effect(reread.Effects, key) == PanelThemes.Effect(expected.Effects, key))
            && reread["accent"] == C("#FF00AA") && reread.Effects.Scanlines == .05);

        var sparse = "{\n  // Just a name.\n  \"id\": \"sparse\",\n  \"name\": \"Sparse\",\n  \"apps\": { \"claude\": \"#111111\" },\n  \"effects\": {}\n}\n";
        var sparseFile = PanelThemes.Parse(sparse);
        var additions = new PanelThemeDraft("sparse");
        additions.SetColor(sparseFile, "surface", C("#123456"));
        additions.SetApp(sparseFile, "codex", C("#222222"));
        additions.SetEffect(sparseFile, "rimWidth", 2);
        var grown = PanelThemes.WriteDraft(sparse, additions);
        var grownFile = PanelThemes.Parse(grown);
        var crlfGrown = PanelThemes.WriteDraft(sparse.Replace("\n", "\r\n", StringComparison.Ordinal), additions);
        var nulled = PanelThemes.WriteDraft("{ \"id\": \"n\", \"colors\": null }", additions);
        bool refused = false;
        try { PanelThemes.WriteDraft("{ \"id\": \"broken\", \"colors\": { \"surface\" \"#000000\" } }", additions); }
        catch (JsonException) { refused = true; }
        check("WriteDraft adds missing sections/keys, preserves CRLF, replaces null objects and refuses malformed JSON",
            grownFile.Colors!["surface"] == "#123456" && grownFile.Apps!["codex"] == "#222222" && grownFile.Apps["claude"] == "#111111" && grownFile.Effects!.RimWidth == 2
            && grown.Contains("// Just a name.", StringComparison.Ordinal)
            && !crlfGrown.Replace("\r\n", "", StringComparison.Ordinal).Contains('\n')
            && PanelThemes.Parse(nulled).Colors!["surface"] == "#123456" && refused);

        // Seed color derivation (Background, Foreground, Accent).
        var darkPalette = PanelThemes.Resolve(dark);
        var lightTheme = PanelThemes.Resolve(PanelThemes.BuiltIn(PanelThemes.Light)!);
        var light = PanelThemes.Derive(darkPalette, PanelThemes.BackgroundKey, C("#F4F4F6"));
        var lightDraft = new PanelThemeDraft("dark");
        foreach (var (key, color) in light) lightDraft.SetColor(dark.File, key, color);
        var lightPalette = PanelThemes.Build("dark", PanelThemes.ApplyDraft(dark.File, lightDraft));
        var navy = PanelThemes.Derive(darkPalette, PanelThemes.BackgroundKey, C("#0B1530"));
        check("Background derivation flips foreground on light surfaces without contrast adjustments and keeps dark foreground/track strengths",
            !lightPalette.IsDark && light["surface"] == C("#F4F4F6") && light["popup"].Luminance > C("#F4F4F6").Luminance && light.ContainsKey("onAccent")
            && lightPalette.Adjustments.All(adjustment => adjustment.Key is not ("textPrimary" or "textSecondary" or "textTertiary"))
            && !navy.ContainsKey("textPrimary") && !navy.ContainsKey("onAccent")
            && navy["track"].A == darkPalette["track"].A && light["track"].A == lightTheme["track"].A);

        var warm = PanelThemes.Derive(darkPalette, PanelThemes.ForegroundKey, C("#FFE8C0"));
        var yellow = PanelThemes.Derive(darkPalette, PanelThemes.AccentKey, C("#FFD60A"));
        var blue = PanelThemes.Derive(darkPalette, PanelThemes.AccentKey, C("#0A3DFF"));
        check("Foreground and accent derivation update only their dependent tokens with readable onAccent contrast",
            warm["clock"] == C("#FFE8C0") && !warm.ContainsKey("surface") && !warm.ContainsKey("accent")
            && yellow.Count == 3 && yellow["onAccent"] == ThemeColor.Black && blue["onAccent"] == ThemeColor.White);

        // Saving drafts as new themes and listing in added order.
        var order = Folder("theme-order");
        var first = PanelThemes.CreateFromTemplate(order, darkPalette);
        var second = PanelThemes.CreateFromTemplate(order, darkPalette);
        var third = PanelThemes.CreateFromTemplate(order, darkPalette);
        File.SetCreationTimeUtc(first, DateTime.UtcNow.AddMinutes(-3)); File.SetCreationTimeUtc(second, DateTime.UtcNow.AddMinutes(-2)); File.SetCreationTimeUtc(third, DateTime.UtcNow.AddMinutes(-1));
        File.Delete(first);
        var again = PanelThemes.CreateFromTemplate(order, darkPalette);
        var listed = PanelThemes.InAddedOrder(PanelThemes.LoadFolder(order)).Select(theme => theme.Path).ToList();
        check("A new theme is listed last in added order even when reusing a deleted filename",
            again == first && listed.SequenceEqual([second, third, first]));

        var folder = Folder("theme-editor");
        var saved = PanelThemes.SaveDraftAsNew(folder, dracula, draft);
        var savedTheme = PanelThemes.LoadFolder(folder).Single(theme => theme.Path == saved);
        var savedPalette = PanelThemes.Resolve(savedTheme);
        var draculaPalette = PanelThemes.Resolve(dracula);
        check("SaveDraftAsNew preserves base appearance with draft overrides",
            savedTheme.Usable && savedTheme.File.Base == "dracula" && savedPalette.Effects.ShadowBlur == 30
            && PanelThemes.Tokens.All(token => savedPalette[token.Key] == draculaPalette[token.Key]));
    }
}
