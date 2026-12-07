using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Configuration;
using Dalamud.Game.Command;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;

namespace JobBar;

[Serializable]
public sealed class Config : IPluginConfiguration
{
    public int Version { get; set; } = 3;
    public bool Open = true;
    public bool Locked;
    public int Layout = 2;       // 0 = una riga, 1 = una riga per categoria, 2 = griglia
    public int Columns = 5;
    public float IconSize = 32;
    public float Opacity = 0.8f;
    public bool ShowLevels = true;
    public bool ShowLabels = true;
}

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IDataManager Data { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ITextureProvider Textures { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;

    private const string Command = "/jobbar";
    internal static Config Cfg = null!;
    private readonly WindowSystem windows = new("JobBar");
    private readonly BarWindow bar;
    internal static SettingsWindow Settings = null!;

    public Plugin()
    {
        Cfg = PluginInterface.GetPluginConfig() as Config ?? new Config();
        if (Cfg.Version < 3)
        {
            Cfg = new Config { Open = Cfg.Open, Locked = Cfg.Locked };
            Save();
        }
        bar = new BarWindow { IsOpen = Cfg.Open };
        windows.AddWindow(bar);
        Settings = new SettingsWindow();
        windows.AddWindow(Settings);
        Commands.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "Mostra/nasconde la barra dei job. /jobbar blocca = blocca/sblocca posizione, /jobbar impostazioni (o l'ingranaggio sulla barra) = impostazioni",
        });
        PluginInterface.UiBuilder.Draw += windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi += Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += OpenSettings;
    }

    internal static void Save() => PluginInterface.SavePluginConfig(Cfg);

    private void Toggle()
    {
        bar.IsOpen = !bar.IsOpen;
        Cfg.Open = bar.IsOpen;
        Save();
    }

    private static void OpenSettings() => Settings.IsOpen = true;

    private void OnCommand(string _, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "blocca":
                Cfg.Locked = !Cfg.Locked;
                Chat.Print($"[JobBar] Barra {(Cfg.Locked ? "bloccata" : "sbloccata")}");
                break;
            case "riga":
                Cfg.Layout = (Cfg.Layout + 1) % 3;
                break;
            case "impostazioni" or "config" or "settings" or "opzioni":
                Settings.Toggle();
                return;
            default:
                Toggle();
                return;
        }
        Save();
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenSettings;
        windows.RemoveAllWindows();
        Commands.RemoveHandler(Command);
    }
}

public sealed unsafe class BarWindow : Window
{
    private record Slot(uint JobId, string Name, string Abbr, int Level, int Category, int Gearset, string GearsetName, int ItemLevel);

    private static readonly string[] CategoryNames = { "Tank", "Healer", "DPS", "Crafter", "Gatherer" };

    private static readonly Vector4[] CategoryColors =
    {
        new(0.35f, 0.58f, 1f, 1f),
        new(0.36f, 0.82f, 0.50f, 1f),
        new(0.93f, 0.38f, 0.38f, 1f),
        new(0.72f, 0.55f, 0.98f, 1f),
        new(0.95f, 0.78f, 0.32f, 1f),
    };

    private const ImGuiWindowFlags BaseFlags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar |
        ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoFocusOnAppearing;

    private List<Slot> slots = new();
    private DateTime lastRefresh = DateTime.MinValue;
    private readonly Dictionary<uint, float> hoverAnim = new();

    public BarWindow() : base("Job###JobBar", BaseFlags)
    {
        RespectCloseHotkey = false;
    }

    public override bool DrawConditions() => Plugin.ClientState.IsLoggedIn;

    public override void PreDraw()
    {
        Flags = BaseFlags;
        if (Plugin.Cfg.Locked) Flags |= ImGuiWindowFlags.NoMove;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 10);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8, 7));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4, 4));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.07f, 0.08f, 0.10f, Plugin.Cfg.Opacity));
        ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(1, 1, 1, 0.10f * Plugin.Cfg.Opacity));
    }

    public override void PostDraw()
    {
        ImGui.PopStyleColor(2);
        ImGui.PopStyleVar(4);
    }

    public override void OnClose()
    {
        Plugin.Cfg.Open = false;
        Plugin.Save();
    }

    // UIPriority: 1-9 tank, 10-19 healer, 20-49 dps, 100+ crafter, 200+ gatherer
    private static int Category(int uiPriority) => uiPriority switch
    {
        < 10 => 0,
        < 20 => 1,
        < 100 => 2,
        < 200 => 3,
        _ => 4,
    };

    // Livelli e gearset cambiano di rado: ricalcolo ogni 2 secondi
    private void Refresh()
    {
        var ps = PlayerState.Instance();
        var gm = RaptureGearsetModule.Instance();
        if (ps == null || gm == null) return;

        // Gearset migliore (item level piu' alto) per ogni job
        var best = new Dictionary<uint, (int index, string name, int ilvl)>();
        for (var g = 0; g < 100; g++)
        {
            var e = gm->GetGearset(g);
            if (e == null || !e->Flags.HasFlag(RaptureGearsetModule.GearsetFlag.Exists)) continue;
            if (!best.TryGetValue(e->ClassJob, out var cur) || e->ItemLevel > cur.ilvl)
                best[e->ClassJob] = (g, e->NameString, e->ItemLevel);
        }

        // Classe e job condividono lo stesso ExpArrayIndex (GLA/PLD, ACN/SMN/SCH): mostro i job sbloccati, altrimenti la classe
        var sheet = Plugin.Data.GetExcelSheet<ClassJob>();
        var list = new List<Slot>();
        foreach (var grp in sheet.Where(c => c.RowId != 0 && c.ExpArrayIndex >= 0 && c.UIPriority > 0).GroupBy(c => c.ExpArrayIndex))
        {
            var level = ps->ClassJobLevels[grp.Key];
            if (level <= 0) continue;
            var jobs = grp.Where(c => c.JobIndex > 0 &&
                (best.ContainsKey(c.RowId) || c.ClassJobParent.RowId == c.RowId ||
                 c.UnlockQuest.RowId == 0 || QuestManager.IsQuestComplete(c.UnlockQuest.RowId))).ToList();
            if (jobs.Count == 0) jobs = grp.Where(c => c.JobIndex == 0).Take(1).ToList();
            foreach (var pick in jobs)
            {
                var hasGs = best.TryGetValue(pick.RowId, out var gs);
                list.Add(new Slot(pick.RowId, Cap(pick.Name.ExtractText()), pick.Abbreviation.ExtractText(), level,
                    Category(pick.UIPriority), hasGs ? gs.index : -1, hasGs ? gs.name : "", hasGs ? gs.ilvl : 0));
            }
        }
        slots = list.OrderBy(s => sheet.GetRow(s.JobId).UIPriority).ToList();
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static uint Col(Vector4 c, float alpha = 1) => ImGui.GetColorU32(new Vector4(c.X, c.Y, c.Z, c.W * alpha));

    public override void Draw()
    {
        if ((DateTime.Now - lastRefresh).TotalSeconds > 2)
        {
            Refresh();
            lastRefresh = DateTime.Now;
        }

        if (slots.Count == 0)
            ImGui.TextDisabled("Nessun job");
        else
            DrawCategories();

        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows) && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            Plugin.Settings.Toggle();
        DrawGear();
    }

    // Ingranaggio nell'angolo in alto a destra: non occupa spazio, piu' visibile col mouse sopra la barra
    private static void DrawGear()
    {
        var icon = FontAwesomeIcon.Cog.ToIconString();
        ImGui.PushFont(UiBuilder.IconFont);
        var fs = ImGui.GetFontSize() * 0.7f;
        var ts = ImGui.CalcTextSize(icon) * 0.7f;
        var font = ImGui.GetFont();
        ImGui.PopFont();

        var winMax = ImGui.GetWindowPos() + ImGui.GetWindowSize();
        var pos = new Vector2(winMax.X - ts.X - 4, ImGui.GetWindowPos().Y + 2);
        var hot = ImGui.IsMouseHoveringRect(pos - new Vector2(2), pos + ts + new Vector2(2), false);
        var winHovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var alpha = hot ? 1f : winHovered ? 0.6f : 0.25f;
        ImGui.GetWindowDrawList().AddText(font, fs, pos, ImGui.GetColorU32(new Vector4(0.9f, 0.9f, 0.95f, alpha)), icon);
        if (hot)
        {
            ImGui.SetTooltip("Impostazioni JobBar");
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left)) Plugin.Settings.Toggle();
        }
    }

    private void DrawCategories()
    {
        var cfg = Plugin.Cfg;
        var currentJob = PlayerState.Instance()->CurrentClassJobId;
        var first = true;
        foreach (var cat in slots.GroupBy(s => s.Category))
        {
            if (!first)
            {
                if (cfg.Layout == 0)
                {
                    // Separatore verticale sottile tra le categorie
                    ImGui.SameLine(0, 7);
                    var p = ImGui.GetCursorScreenPos();
                    var h = cfg.IconSize + (cfg.ShowLabels ? LabelHeight() + 4 : 0);
                    ImGui.GetWindowDrawList().AddLine(p + new Vector2(0, h * 0.15f), p + new Vector2(0, h * 0.95f),
                        ImGui.GetColorU32(new Vector4(1, 1, 1, 0.10f)), 1);
                    ImGui.SameLine(0, 8);
                }
                else ImGui.Dummy(new Vector2(0, 2));
            }
            first = false;

            var color = CategoryColors[cat.Key];
            var items = cat.ToList();
            ImGui.BeginGroup();
            if (cfg.ShowLabels)
            {
                if (cfg.Layout == 1) RowLabel(CategoryNames[cat.Key], color);
                else Label(CategoryNames[cat.Key], color);
            }
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0 && !(cfg.Layout == 2 && i % Math.Max(1, cfg.Columns) == 0)) ImGui.SameLine();
                DrawSlot(items[i], color, items[i].JobId == currentJob);
            }
            ImGui.EndGroup();
        }
    }

    private static float LabelScale => 0.78f;
    private static float LabelHeight() => ImGui.GetFontSize() * LabelScale;

    // Nome categoria piccolo sopra le icone
    private static void Label(string text, Vector4 color)
    {
        var fs = ImGui.GetFontSize() * LabelScale;
        var size = ImGui.CalcTextSize(text.ToUpperInvariant()) * LabelScale;
        var p = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        dl.AddCircleFilled(p + new Vector2(3, fs / 2 + 0.5f), 2.5f, Col(color));
        dl.AddText(ImGui.GetFont(), fs, p + new Vector2(9, 0), Col(color, 0.9f), text.ToUpperInvariant());
        ImGui.Dummy(new Vector2(size.X + 9, fs));
    }

    // Nome categoria a sinistra della riga (disposizione "riga per categoria")
    private static void RowLabel(string text, Vector4 color)
    {
        var fs = ImGui.GetFontSize() * LabelScale;
        var width = ImGui.CalcTextSize("GATHERER").X * LabelScale + 14;
        var h = Plugin.Cfg.IconSize;
        var p = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(p + new Vector2(0, h * 0.2f), p + new Vector2(2.5f, h * 0.8f), Col(color), 1);
        dl.AddText(ImGui.GetFont(), fs, p + new Vector2(8, (h - fs) / 2), Col(color, 0.9f), text.ToUpperInvariant());
        ImGui.Dummy(new Vector2(width, h));
        ImGui.SameLine();
    }

    private void DrawSlot(Slot s, Vector4 role, bool current)
    {
        var cfg = Plugin.Cfg;
        var size = new Vector2(cfg.IconSize);
        var disabled = s.Gearset < 0;
        var rounding = cfg.IconSize * 0.22f;

        var pos = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton($"##job{s.JobId}", size);
        var hovered = ImGui.IsItemHovered();
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && !disabled && !current)
            RaptureGearsetModule.Instance()->EquipGearset(s.Gearset);

        hoverAnim.TryGetValue(s.JobId, out var t);
        t = Math.Clamp(t + (hovered && !disabled ? 1 : -1) * ImGui.GetIO().DeltaTime * 8, 0, 1);
        hoverAnim[s.JobId] = t;

        var dl = ImGui.GetWindowDrawList();
        var end = pos + size;

        // Casella: piu' chiara all'hover, colore della categoria se e' il job attuale
        var bg = current ? Col(role, 0.28f) : ImGui.GetColorU32(new Vector4(1, 1, 1, 0.04f + 0.08f * t));
        dl.AddRectFilled(pos, end, bg, rounding);

        // Icona un po' rientrata, cresce all'hover
        var inset = cfg.IconSize * (0.10f - 0.05f * t);
        var wrap = Plugin.Textures.GetFromGameIcon(new GameIconLookup(62100 + s.JobId)).GetWrapOrEmpty();
        var alpha = disabled ? 0.25f : current ? 1f : 0.80f + 0.20f * t;
        dl.AddImageRounded(wrap.Handle, pos + new Vector2(inset), end - new Vector2(inset), Vector2.Zero, Vector2.One,
            ImGui.GetColorU32(new Vector4(1, 1, 1, alpha)), rounding * 0.8f);

        if (current)
            dl.AddRect(pos, end, Col(role), rounding, ImDrawFlags.None, 1.5f);
        else if (!disabled)
        {
            // Trattino colorato in basso, si allarga all'hover
            var w = cfg.IconSize * (0.25f + 0.25f * t);
            var cx = pos.X + cfg.IconSize / 2;
            dl.AddRectFilled(new Vector2(cx - w / 2, end.Y - 2.5f), new Vector2(cx + w / 2, end.Y - 1), Col(role, 0.55f + 0.45f * t), 1);
        }

        if (cfg.ShowLevels)
        {
            // Livello in una piccola etichetta in alto a destra
            var fs = Math.Max(10f, ImGui.GetFontSize() * Math.Clamp(cfg.IconSize / 44f, 0.6f, 0.85f));
            var text = s.Level.ToString();
            var ts = ImGui.CalcTextSize(text) * (fs / ImGui.GetFontSize());
            var pad = new Vector2(3, 0);
            var bMax = new Vector2(end.X + 1, pos.Y - 1 + ts.Y);
            var bMin = new Vector2(bMax.X - ts.X - pad.X * 2, pos.Y - 1);
            dl.AddRectFilled(bMin, bMax, ImGui.GetColorU32(new Vector4(0.05f, 0.05f, 0.07f, disabled ? 0.5f : 0.85f)), ts.Y / 2);
            var tc = disabled ? new Vector4(0.6f, 0.6f, 0.6f, 0.6f)
                : s.Level >= 100 ? new Vector4(1f, 0.84f, 0.35f, 1f)
                : new Vector4(0.92f, 0.92f, 0.95f, 1f);
            dl.AddText(ImGui.GetFont(), fs, bMin + pad, ImGui.GetColorU32(tc), text);
        }

        if (hovered)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8, 6));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 6);
            ImGui.BeginTooltip();
            ImGui.TextColored(role, s.Name);
            ImGui.SameLine();
            ImGui.TextDisabled($"Lv {s.Level}");
            if (disabled) ImGui.TextColored(new Vector4(1, 0.5f, 0.5f, 1), "Nessun gearset salvato");
            else ImGui.TextDisabled($"{s.GearsetName} · iL {s.ItemLevel}{(current ? " · attuale" : "")}");
            ImGui.EndTooltip();
            ImGui.PopStyleVar(2);
        }
    }
}

public sealed class SettingsWindow : Window
{
    public SettingsWindow() : base("Impostazioni JobBar###JobBarSettings", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse)
    {
    }

    public override void Draw()
    {
        var cfg = Plugin.Cfg;
        var changed = false;
        ImGui.SetNextItemWidth(170);
        changed |= ImGui.Combo("Disposizione", ref cfg.Layout, "Una riga Riga per categoria Griglia ");
        if (cfg.Layout == 2)
        {
            ImGui.SetNextItemWidth(170);
            changed |= ImGui.SliderInt("Colonne", ref cfg.Columns, 2, 12);
        }
        ImGui.SetNextItemWidth(170);
        changed |= ImGui.SliderFloat("Dimensione icone", ref cfg.IconSize, 22, 56, "%.0f");
        ImGui.SetNextItemWidth(170);
        changed |= ImGui.SliderFloat("Opacità sfondo", ref cfg.Opacity, 0, 1, "%.2f");
        changed |= ImGui.Checkbox("Nomi categorie", ref cfg.ShowLabels);
        changed |= ImGui.Checkbox("Mostra livelli", ref cfg.ShowLevels);
        changed |= ImGui.Checkbox("Blocca posizione", ref cfg.Locked);
        ImGui.Spacing();
        ImGui.TextDisabled("Apri: ingranaggio sulla barra, tasto destro, /jobbar impostazioni");
        if (changed) Plugin.Save();
    }
}
