using System.Text.Json;
using System.Text.Json.Nodes;
using BrimDeck.Core;

// Expanded monitor settings, visible readings and sensor demand across page sizes.
internal static class ExpandedMonitorTests
{
    private static readonly ExpandedItem[] Every = [.. Enum.GetValues<ExpandedItem>()];

    internal static void Run(Action<string, bool> check)
    {
        ExpandedGridTests.Run(check);
        Table(check);
        Network(check);
        SettingsFile(check);
        Cards(check);
        Special(check);
        Properties(check);
        Stability(check);
    }

    private static void Cards(Action<string, bool> check)
    {
        var old = SettingsMigrations.Read("""{"AppVersion":"9.0.0","MonitorStorage":false,"CoreDisplay":1}""");
        bool oldDefaults = !old.ExpandedCustomCards && old.ExpandedCardOrder.Count == 0 && old.CoreDisplay == CoreDisplay.Columns && !old.ShowsExpanded(ExpandedItem.Storage);
        old.ExpandedCustomCards = true;
        old.ExpandedCardOrder = [new(ExpandedItem.Storage, " d: ", true), new(ExpandedItem.Upload), new(ExpandedItem.Storage, "D:"),
            new(ExpandedItem.Storage, "folder"), new(ExpandedItem.Processes), new(ExpandedItem.Memory, "D:")];
        var back = SettingsMigrations.Read(JsonSerializer.Serialize(old));
        var copy = back.Copy();
        copy.ExpandedCardOrder.Clear();
        var savedProfile = Profiles.Values(back);
        var switched = Profiles.With(back, JsonNode.Parse("""{"CoreDisplay":2}""")!.AsObject());
        var restored = Profiles.With(switched, savedProfile);
        check("Expanded customization: card order migrates, deduplicates, deep-copies, round-trips and restores via profiles",
            oldDefaults && back.ExpandedCustomCards && back.CoreDisplay == CoreDisplay.Columns
            && back.ExpandedCardOrder.SequenceEqual([new(ExpandedItem.Storage, "D:", true), new(ExpandedItem.Upload), new(ExpandedItem.Memory)])
            && !switched.ExpandedCustomCards && switched.ExpandedCardOrder.Count == 0 && switched.CoreDisplay == CoreDisplay.Matrix
            && restored.ExpandedCustomCards && restored.ExpandedCardOrder.SequenceEqual(back.ExpandedCardOrder));

        ExpandedItem[] items = [ExpandedItem.Cpu, ExpandedItem.Memory, ExpandedItem.Download, ExpandedItem.Upload, ExpandedItem.Storage, ExpandedItem.Processes];
        var cards = ExpandedCards.Resolve(back.ExpandedCardOrder, items, ["C:", "E:"]);
        var ends = new ExpandedCard[] { new(ExpandedItem.Power), new(ExpandedItem.Download), new(ExpandedItem.Upload), new(ExpandedItem.Memory) };
        check("Expanded customization: disconnected drive survives, new drives append, and half-width pairing respects full-width barriers",
            cards.SequenceEqual([new(ExpandedItem.Storage, "D:", true), new(ExpandedItem.Upload), new(ExpandedItem.Memory),
                new(ExpandedItem.Download), new(ExpandedItem.Storage, "C:"), new(ExpandedItem.Storage, "E:")])
            && ExpandedCards.Place([cards[1], cards[0], .. cards.Skip(2)], true).SequenceEqual([(0, 0, 2), (1, 0, 2), (2, 0, 1), (2, 1, 1), (3, 0, 1), (3, 1, 1)])
            && ExpandedCards.Place(cards, false).SequenceEqual(Enumerable.Range(0, cards.Count).Select(row => (row, 0, 2)))
            && ExpandedCards.Place(ends, true).SequenceEqual([(0, 0, 2), (1, 0, 1), (1, 1, 1), (2, 0, 2)])
            && ExpandedCards.Place([ends[0], ends[2], ends[3]], true).SequenceEqual([(0, 0, 2), (1, 0, 1), (1, 1, 1)]));

        var content = new ExpandedCardContent(cards, AwaitingDrives: false, WatchDrives: true);
        var wide = ExpandedLayout.For(items, 1200, 320, cardContent: content);
        var narrow = ExpandedLayout.For(items, 300, 100, cardContent: content);
        var waiting = new ExpandedCardContent([], AwaitingDrives: true, WatchDrives: true);
        var drives = ExpandedLayout.For([ExpandedItem.Storage], 300, 120, cardContent: waiting);
        var detached = ExpandedLayout.For([ExpandedItem.Storage], 300, 120, cardContent: waiting with { AwaitingDrives = false });
        check("Expanded customization: planner adapts columns/list placement and keeps storage demand while awaiting or detached",
            wide.CardsTwoColumns && wide.Part(ExpandedItem.Cpu) is not null && wide.CardsHeight > narrow.CardsHeight
            && wide.List == ExpandedList.Side && !narrow.CardsTwoColumns
            && wide.Demand(false) == (ExpandedDemand.Cpu | ExpandedDemand.Memory | ExpandedDemand.Network | ExpandedDemand.Storage | ExpandedDemand.Processes)
            && drives.Kind == ExpandedKind.Readings && drives.CardsHeight > 0 && drives.Demand(false) == ExpandedDemand.Storage
            && detached.Kind == ExpandedKind.Unavailable && detached.Demand(false) == ExpandedDemand.Storage);

        ExpandedPlan Sized(double panelWidth, double height, ExpandedPlan? previous = null)
            => ExpandedLayout.For(items, panelWidth - 40, height, null, null, MonitorMain.Cpu, previous, content);
        var initial = Sized(766, 344);
        var above = Sized(767, 344, initial);
        var below = Sized(766, 344, above);
        var expanded = Sized(850, 344, below);
        var contracted = Sized(770, 344, Sized(812, 344, expanded));
        var shorter = Sized(767, 150, above);
        check("Expanded customization: column hysteresis absorbs 1-DIP jitter, reflows across dead band, and preserves scroll viewport",
            initial.List == ExpandedList.Side && !initial.CardsTwoColumns && above.Signature == initial.Signature && below.Signature == initial.Signature
            && expanded.CardsTwoColumns && !contracted.CardsTwoColumns && !shorter.CardsTwoColumns && shorter.CardsHeight < above.CardsHeight && shorter.Height == 150);

        var listBelow = Sized(599, 344);
        var nearListBoundary = Sized(600, 344, listBelow);
        var listSide = Sized(640, 344, nearListBoundary);
        var nearFromSide = Sized(599, 344, listSide);
        var listHidden = ExpandedLayout.For(items.Where(item => item != ExpandedItem.Processes), 510, 254, cardContent: content);
        var justEnabled = Sized(550, 254, listHidden);
        var tooShortForList = Sized(550, 244, justEnabled);
        check("Expanded customization: list placement has hysteresis, enables immediately when toggled, and hides when too short",
            listBelow.List == ExpandedList.Below && nearListBoundary.Signature == listBelow.Signature
            && listSide.List == ExpandedList.Side && nearFromSide.Signature == listSide.Signature
            && listHidden.List == ExpandedList.None && justEnabled.List == ExpandedList.Below
            && tooShortForList.List == ExpandedList.None && tooShortForList.ListBox == default);

        old.ExpandedCardOrder = [new(ExpandedItem.Memory) { CompactMemoryBar = true }, new(ExpandedItem.Download) { CompactMemoryBar = true }];
        var compact = SettingsMigrations.Read(JsonSerializer.Serialize(old));
        ExpandedCardContent WithBar(bool compactBar) => new([new ExpandedCard(ExpandedItem.Memory) { CompactMemoryBar = compactBar }], false, false);
        var normalBar = ExpandedLayout.For([ExpandedItem.Memory], 560, 200, cardContent: WithBar(false));
        var compactBar = ExpandedLayout.For([ExpandedItem.Memory], 560, 200, cardContent: WithBar(true));
        check("Expanded customization: CompactMemoryBar applies only to Memory and refreshes signature without changing allocation",
            compact.ExpandedCardOrder.SequenceEqual([new(ExpandedItem.Memory) { CompactMemoryBar = true }, new(ExpandedItem.Download)])
            && compactBar.Signature != normalBar.Signature && compactBar.Parts.SequenceEqual(normalBar.Parts));

        ExpandedItem[] selected = [ExpandedItem.Cpu, ExpandedItem.Memory, ExpandedItem.Power, ExpandedItem.Storage, ExpandedItem.Frames];
        var defaults = ExpandedCards.Resolve(null, selected, ["D:"]);
        var inline = ExpandedCards.Resolve([new(ExpandedItem.Memory), new(ExpandedItem.Power), new(ExpandedItem.Storage, "D:"), new(ExpandedItem.Frames)], selected, ["D:"]);
        var mixed = new ExpandedCardContent(inline, false, true);
        var arranged = ExpandedLayout.For(selected, 800, 344, new(1, 1), cardContent: mixed);
        var unavailablePower = ExpandedLayout.For(selected, 800, 344, new(1, 0), cardContent: mixed);
        var separate = ExpandedLayout.For(selected, 800, 344, new(1, 1), cardContent: mixed with { Cards = defaults });
        check("Expanded customization: inline Power/Frames use full rows, omit when unavailable, and restore normal bands when removed",
            defaults.SequenceEqual([new(ExpandedItem.Memory), new(ExpandedItem.Storage, "D:")])
            && ExpandedCards.Place(inline, true).SequenceEqual([(0, 0, 2), (1, 0, 2), (2, 0, 2), (3, 0, 2)])
            && arranged.Parts.All(part => part.Item is not (ExpandedItem.Power or ExpandedItem.Frames))
            && arranged.Demand(false).HasFlag(ExpandedDemand.Power | ExpandedDemand.Frames)
            && unavailablePower.CardContent!.Cards.All(card => card.Item != ExpandedItem.Power) && !unavailablePower.Demand(false).HasFlag(ExpandedDemand.Power)
            && separate.Part(ExpandedItem.Power) is not null && separate.Part(ExpandedItem.Frames) is not null);

        var readings = ExpandedMonitor.Defaults(frames: true);
        var moved = ExpandedCards.ArrangePageSections(readings, [ExpandedItem.Memory, ExpandedItem.Frames, ExpandedItem.Cpu], inlinePower: true, inlineFrames: false);
        var visible = ExpandedMonitor.Shown(ExpandedMonitor.Normalize(moved));
        var minimum = ExpandedLayout.For(selected.Prepend(ExpandedItem.Gpu), 408, 102, new(1, 1), cardContent: mixed);
        var pairedRows = ExpandedLayout.For([ExpandedItem.Download, ExpandedItem.Memory, ExpandedItem.Storage, ExpandedItem.Upload], 760, 400,
            cardContent: new([new(ExpandedItem.Download), new(ExpandedItem.Memory), new(ExpandedItem.Storage, "C:"), new(ExpandedItem.Upload)], false, true));
        double line = ExpandedCards.LineHeight(pairedRows.Steps.Body), spacing = 2 * ExpandedCards.VerticalPadding + ExpandedCards.RowGap + 1;
        check("Expanded customization: page section arrangement, minimum memory card fit, and memory row extra height",
            visible.Select(item => ExpandedCards.PageSection(item, true, false)).Distinct().SequenceEqual([ExpandedItem.Memory, ExpandedItem.Frames, ExpandedItem.Cpu, ExpandedItem.Processes])
            && !minimum.CardsTwoColumns && minimum.CardsHeight >= Math.Ceiling(minimum.Body * 1.7 + 31) + 1 && minimum.Part(ExpandedItem.Cpu) is not null
            && pairedRows.CardsTwoColumns && pairedRows.Parts.Single().Box.Y == 0
            && Math.Abs(pairedRows.CardsHeight - (ExpandedCards.MemoryHeight(pairedRows.Steps.Body) + line + 2 * spacing)) < 1);
    }

    private static ExpandedBox Page(ExpandedPlan plan) => new(0, 0, plan.Width, plan.Height);

    private static void Table(Action<string, bool> check)
    {
        var defaults = ExpandedMonitor.Defaults();
        var off = ExpandedMonitor.Defaults(processes: false, storage: false, power: false, frames: true);
        check("Expanded table: defaults and legacy switches select expected items",
            defaults.Select(r => r.Item).SequenceEqual(ExpandedMonitor.Order)
            && ExpandedMonitor.Shown(defaults).SequenceEqual([ExpandedItem.Cpu, ExpandedItem.Gpu, ExpandedItem.Memory, ExpandedItem.Download, ExpandedItem.Upload, ExpandedItem.Storage, ExpandedItem.Power, ExpandedItem.Processes])
            && ExpandedMonitor.Shown(off).SequenceEqual([ExpandedItem.Cpu, ExpandedItem.Gpu, ExpandedItem.Memory, ExpandedItem.Download, ExpandedItem.Upload, ExpandedItem.Frames])
            && ExpandedMonitor.Switches(off) == (false, false, false, true));
        var messy = ExpandedMonitor.Normalize([new() { Item = ExpandedItem.Power }, null, new() { Item = (ExpandedItem)99 }, new() { Item = ExpandedItem.Power, Visible = false },
            new() { Item = ExpandedItem.Cpu, Visible = false }]);
        var nothing = ExpandedMonitor.Normalize(ExpandedMonitor.Order.Select(item => new ExpandedReading { Item = item, Visible = false }));
        check("Expanded table: normalizes unknown/duplicate items, appends missing ones, and preserves all-hidden",
            messy.Count == 9 && messy[0].Item == ExpandedItem.Power && messy[0].Visible && messy[1].Item == ExpandedItem.Cpu && !messy[1].Visible
            && messy.Select(r => r.Item).Distinct().Count() == 9 && ExpandedMonitor.Shown(nothing).Count == 0 && nothing.Count == 9);
        check("Expanded table: sensor demand includes only chosen readings and gates temperatures",
            ExpandedMonitor.Demand([], true) == ExpandedDemand.None
            && ExpandedMonitor.Demand([ExpandedItem.Memory, ExpandedItem.Upload], true) == (ExpandedDemand.Memory | ExpandedDemand.Network)
            && ExpandedMonitor.Demand([ExpandedItem.Cpu], true) == (ExpandedDemand.Cpu | ExpandedDemand.Temperatures)
            && ExpandedMonitor.Demand([ExpandedItem.Storage], false) == ExpandedDemand.Storage);
    }

    private static void Network(Action<string, bool> check)
    {
        var moved = ExpandedMonitor.Normalize(ExpandedMonitor.Order.Reverse().Select(i => new ExpandedReading { Item = i }));
        var swapped = ExpandedMonitor.Swap(ExpandedMonitor.Defaults(), ExpandedItem.Memory);
        var rates = ExpandedMonitor.Swap(swapped, ExpandedItem.Download);
        check("Expanded table: block items stay grouped and Swap reorders memory/network and download/upload",
            moved.Select(r => r.Item).SequenceEqual([ExpandedItem.Processes, ExpandedItem.Power, ExpandedItem.Storage, ExpandedItem.Frames,
                ExpandedItem.Upload, ExpandedItem.Download, ExpandedItem.Memory, ExpandedItem.Cpu, ExpandedItem.Gpu])
            && swapped.Select(r => r.Item).Skip(2).Take(3).SequenceEqual([ExpandedItem.Download, ExpandedItem.Upload, ExpandedItem.Memory])
            && rates.Select(r => r.Item).Skip(2).Take(3).SequenceEqual([ExpandedItem.Upload, ExpandedItem.Download, ExpandedItem.Memory]));

        var hidden = ExpandedMonitor.Arrange(rates, [ExpandedItem.Power, ExpandedItem.Storage, ExpandedItem.Cpu]);
        hidden.First(r => r.Item == ExpandedItem.Storage).Visible = false; hidden.First(r => r.Item == ExpandedItem.Upload).Visible = false;
        var restored = ExpandedMonitor.InDefaultOrder(hidden);
        var arranged = ExpandedMonitor.Arrange(ExpandedMonitor.Defaults(), [ExpandedItem.Storage, ExpandedItem.Cpu, ExpandedItem.Power, ExpandedItem.Memory]);
        check("Expanded table: Arrange moves blocks in place, InDefaultOrder restores order keeping visibility, and IsDefaultOrder ignores Processes",
            !ExpandedMonitor.IsDefaultOrder(hidden) && restored.Select(r => r.Item).SequenceEqual(ExpandedMonitor.Order) && ExpandedMonitor.IsDefaultOrder(restored)
            && restored.All(r => r.Visible == hidden.First(h => h.Item == r.Item).Visible)
            && ExpandedMonitor.IsDefaultOrder([new() { Item = ExpandedItem.Processes }])
            && arranged.Select(r => r.Item).SequenceEqual([ExpandedItem.Storage, ExpandedItem.Cpu, ExpandedItem.Gpu, ExpandedItem.Frames, ExpandedItem.Power,
                ExpandedItem.Memory, ExpandedItem.Download, ExpandedItem.Upload, ExpandedItem.Processes]));

        // Split-network migration: legacy Network (item 3) becomes Download followed by Upload with matching visibility.
        var split = ExpandedMonitor.Normalize([new() { Item = ExpandedItem.Memory }, new() { Item = ExpandedItem.Download, Visible = false }, new() { Item = ExpandedItem.Cpu }]);
        var old = SettingsMigrations.Read("{\"AppVersion\":\"9.0.0\",\"ExpandedReadings\":[{\"Item\":3,\"Visible\":true},{\"Item\":0,\"Visible\":true}]}");
        check("Expanded migration: legacy network item 3 splits into Download followed by Upload with matching visibility",
            (int)ExpandedItem.Download == 3 && (int)ExpandedItem.Upload > (int)ExpandedItem.Processes
            && split.Select(r => r.Item).Take(4).SequenceEqual([ExpandedItem.Memory, ExpandedItem.Download, ExpandedItem.Upload, ExpandedItem.Cpu]) && !split[2].Visible
            && old.ExpandedReadings.Take(5).Select(r => r.Item).SequenceEqual([ExpandedItem.Download, ExpandedItem.Upload, ExpandedItem.Memory, ExpandedItem.Cpu, ExpandedItem.Gpu]) && old.ExpandedReadings[1].Visible);

        var content = new ExpandedContent(1, 1);
        var both = ExpandedLayout.For([ExpandedItem.Download, ExpandedItem.Upload], 620, 200, content);
        var down = ExpandedLayout.For([ExpandedItem.Download], 620, 200, content);
        var up = ExpandedLayout.For([ExpandedItem.Upload], 620, 200, content);
        var upFirst = ExpandedLayout.For([ExpandedItem.Upload, ExpandedItem.Download], 620, 200, content);
        check("Expanded layout: download/upload share one block with consistent box and distinct signatures for toggles and order",
            both.Parts.Count == 1 && both.Downloads && both.Uploads && down.Downloads && !down.Uploads && up.Uploads && !up.Downloads
            && both.Parts[0].Box == down.Parts[0].Box && down.Parts[0].Box == up.Parts[0].Box
            && upFirst.UploadFirst && !both.UploadFirst && upFirst.Signature != both.Signature && down.Signature != both.Signature);
    }

    private static void SettingsFile(Action<string, bool> check)
    {
        var old = SettingsMigrations.Read("""{"AppVersion":"1.2.0","MonitorProcesses":false,"MonitorStorage":true,"MonitorPower":false,"MonitorFrames":true}""");
        var fresh = new DeckSettings();
        bool matchesDefaults = ExpandedMonitor.Shown(fresh.ExpandedReadings).SequenceEqual(ExpandedMonitor.Shown(ExpandedMonitor.Defaults()));
        fresh.MonitorStorage = false;
        check("Expanded settings: pre-table files follow old switches and omit unset ExpandedReadings on save",
            ExpandedMonitor.Shown(old.ExpandedReadings).SequenceEqual([ExpandedItem.Cpu, ExpandedItem.Gpu, ExpandedItem.Memory, ExpandedItem.Download, ExpandedItem.Upload, ExpandedItem.Frames, ExpandedItem.Storage])
            && JsonSerializer.SerializeToNode(old)!.AsObject()["ExpandedReadings"] is null
            && matchesDefaults && !ExpandedMonitor.Shown(fresh.ExpandedReadings).Contains(ExpandedItem.Storage));

        var chosen = new DeckSettings { ExpandedReadings = [new() { Item = ExpandedItem.Download }, new() { Item = ExpandedItem.Cpu, Visible = false }, new() { Item = ExpandedItem.Processes, Visible = false }] };
        chosen.Normalize();
        var back = SettingsMigrations.Read(JsonSerializer.Serialize(chosen));
        var copy = chosen.Copy();
        copy.ExpandedReadings[0].Visible = false;
        check("Expanded settings: explicit table syncs old switches, round-trips in order, and deep-copies",
            chosen.ExpandedReadings.Count == 9 && !chosen.MonitorProcesses && chosen.MonitorStorage && chosen.MonitorPower && !chosen.MonitorFrames
            && back.ExpandedReadings.Select(r => (r.Item, r.Visible)).SequenceEqual(chosen.ExpandedReadings.Select(r => (r.Item, r.Visible)))
            && chosen.ExpandedReadings[0].Visible && !copy.ExpandedReadings[0].Visible);

        var none = new DeckSettings { ExpandedReadings = [.. ExpandedMonitor.Order.Select(item => new ExpandedReading { Item = item, Visible = false })] };
        none.Normalize();
        var noneBack = SettingsMigrations.Read(JsonSerializer.Serialize(none));
        var newer = SettingsMigrations.Read("""{"AppVersion":"9.0.0","ExpandedReadings":[{"Item":42,"Visible":true},{"Item":2,"Visible":true},{"Item":0,"Visible":false}]}""");
        newer.Normalize();
        check("Expanded settings: all-hidden round-trips and unknown future items are dropped on normalize",
            ExpandedMonitor.Shown(noneBack.ExpandedReadings).Count == 0 && !noneBack.MonitorProcesses && !noneBack.MonitorStorage && !noneBack.MonitorPower && !noneBack.MonitorFrames
            && newer.ExpandedReadings.Count == 9 && newer.ExpandedReadings[0].Item == ExpandedItem.Memory);
    }

    private static void Special(Action<string, bool> check)
    {
        var content = new ExpandedContent(4, 2);
        var empty = ExpandedLayout.For([], 620, 220, content);
        var unavailable = ExpandedLayout.For([ExpandedItem.Storage, ExpandedItem.Power], 620, 220, new(0, 0));
        var list = ExpandedLayout.For([ExpandedItem.Processes], 620, 220, content);
        check("Expanded layout: handles empty selection, unavailable-only selection, and full-page process list",
            empty.Kind == ExpandedKind.Empty && empty.Demand(true) == ExpandedDemand.None
            && unavailable.Kind == ExpandedKind.Unavailable && unavailable.Dropped.Count == 2 && unavailable.Demand(false) == ExpandedDemand.None
            && list.Kind == ExpandedKind.List && list.List == ExpandedList.Full && list.ListBox == new ExpandedBox(0, 0, 620, 220) && list.Demand(true) == ExpandedDemand.Processes);

        var cpuOnly = ExpandedLayout.For([ExpandedItem.Cpu], 620, 260, content);
        var memoryOnly = ExpandedLayout.For([ExpandedItem.Memory], 620, 260, content);
        var drives = ExpandedLayout.For([ExpandedItem.Storage], 620, 400, new(12, 0));
        var pair = ExpandedLayout.For([ExpandedItem.Cpu, ExpandedItem.Gpu], 620, 220, content, main: MonitorMain.Gpu);
        check("Expanded layout: solo gauge/memory/drives and paired main-GPU sizing",
            cpuOnly.Part(ExpandedItem.Cpu) is { Form: ExpandedForm.Solo } p && p.Box.Height == 260 && cpuOnly.Hole == 0
            && memoryOnly.Part(ExpandedItem.Memory)!.Form == ExpandedForm.Blocks
            && drives.Steps.StorageLines == 6 && drives.Steps.StorageColumns == 2 && ExpandedLayout.For([ExpandedItem.Cpu, ExpandedItem.Storage], 620, 400, new(12, 0)).Steps.StorageLines <= 3
            && pair.Part(ExpandedItem.Gpu) is { Form: ExpandedForm.Pair } big && pair.Part(ExpandedItem.Cpu) is { Form: ExpandedForm.Pair } small
            && big.Box.Width > small.Box.Width && big.Box.X < small.Box.X);

        var memoryNetwork = ExpandedLayout.For([ExpandedItem.Download, ExpandedItem.Memory], 620, 60, content);
        var reordered = ExpandedLayout.For([ExpandedItem.Power, ExpandedItem.Cpu, ExpandedItem.Memory], 620, 260, content);
        check("Expanded layout: parts follow table order horizontally on shared lines and vertically when stacked",
            memoryNetwork.Part(ExpandedItem.Download)!.Box.X < memoryNetwork.Part(ExpandedItem.Memory)!.Box.X && memoryNetwork.Steps.Metrics == MetricsMode.Line
            && reordered.Part(ExpandedItem.Power)!.Box.Y < reordered.Part(ExpandedItem.Cpu)!.Box.Y && reordered.Part(ExpandedItem.Cpu)!.Box.Y < reordered.Part(ExpandedItem.Memory)!.Box.Y);

        var nan = ExpandedLayout.For(Every, double.NaN, -4, content, new FontMetrics(double.NaN, double.PositiveInfinity));
        var tiny = ExpandedLayout.For([ExpandedItem.Frames], 400, 12, content);
        check("Expanded layout: invalid/tiny dimensions stay finite, squeezed and inside bounds",
            nan.Parts.All(part => part.Box.Inside(Page(nan), .5) && double.IsFinite(part.Box.Height))
            && tiny.Part(ExpandedItem.Frames) is { } line && tiny.Squeezed && line.Box.Inside(Page(tiny), .5) && tiny.Parts.All(part => part.Box.Bottom <= 12.01));
    }

    private static void Properties(Action<string, bool> check)
    {
        // The normal page and a constrained page with a larger font exercise fitting and dropping.
        foreach (var (width, height, font) in new[] { (860, 400, FontMetrics.Default), (440, 120, new FontMetrics(1.5, 1.7)) })
        {
            ExpandedItem[] chosen = [ExpandedItem.Cpu, ExpandedItem.Memory, ExpandedItem.Storage, ExpandedItem.Processes];
            var plan = ExpandedLayout.For(chosen, width, height, new(4, 2), font);
            var boxes = plan.Parts.Select(part => part.Box).Append(plan.ListBox).Where(box => box != default).ToArray();
            check($"Expanded layout at {width}x{height}: non-overlapping inside bounds and demand stays within selection",
                boxes.Length > 0 && boxes.All(box => box.Inside(Page(plan), .5))
                && boxes.SelectMany((box, i) => boxes.Skip(i + 1).Select(other => box.Overlaps(other))).All(overlaps => !overlaps)
                && plan.Shown.Concat(plan.Dropped).Order().SequenceEqual(chosen.Order())
                && (plan.Demand(true) & ~ExpandedMonitor.Demand(chosen, true)) == 0);
        }
        var scaled = ExpandedLayout.For(Every, 900, 450, new(4, 2), new FontMetrics(1.5, 1.7));
        var unit = ExpandedLayout.For(Every, 600, 300, new(4, 2));
        check("Expanded layout: 150% font scale scales boxes linearly in 1.5x viewport",
            scaled.Steps == unit.Steps && scaled.Parts.Count == unit.Parts.Count
            && scaled.Parts.Zip(unit.Parts).All(pair => pair.First.Item == pair.Second.Item && Math.Abs(pair.First.Box.Height - pair.Second.Box.Height * 1.5) < .01 && Math.Abs(pair.First.Box.Y - pair.Second.Box.Y * 1.5) < .01));
    }

    private static void Stability(Action<string, bool> check)
    {
        var items = ExpandedMonitor.Shown(ExpandedMonitor.Defaults());
        var content = new ExpandedContent(3, 1);
        double step = 0; ExpandedPlan? below = null;
        for (double height = 100; height < 400; height += 1)
        {
            var a = ExpandedLayout.For(items, 700, height, content); var b = ExpandedLayout.For(items, 700, height + 1, content);
            if (a.Signature != b.Signature) { step = height + 1; below = a; break; }
        }
        check("Expanded layout: a size held at a step does not flip back and forth", below is not null
            && ExpandedLayout.For(items, 700, step, content, null, MonitorMain.Cpu, below).Signature == below.Signature
            && ExpandedLayout.For(items, 700, step + ExpandedLayout.Hysteresis + 2, content, null, MonitorMain.Cpu, below).Signature != below.Signature);
    }
}
