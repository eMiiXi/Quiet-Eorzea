using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Game.Config;
using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.Sound;
using FFXIVClientStructs.STD;
using InteropGenerator.Runtime;

namespace QuietEorzea;

public sealed class Config : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool MuteBgm;
    public bool MuteHousingBgm;
    public bool MuteCrafting = true;
    public bool OnlyOnCraftingJob;
    public bool Listen;
    public bool NotOnDuty;
    public bool MuteCrystals;
    public bool MuteAmbient;
    public bool MuteHousingItems;
    public bool MuteOutdoor;
    public bool? AmbientMuteBefore;   // the game setting to put back
    public List<string> OutdoorRules = new();
    public List<string> HousingRules = new();
    public List<string> AmbientRules = new();
    public bool MuteOther = true;
    public List<string> CraftRules = new();
    public List<string> OtherRules = new();
}

public sealed unsafe class Plugin : IDalamudPlugin
{
    private const uint Scene = 1;        // scene 0 is left alone, so Orchestrion can still play there
    private const ushort Silence = 1;    // the game's silent BGM entry
    private const string Crystal = "placednpc_ethelight";   // aetheryte hum
    private const string Note = "Muting all crafting sounds also mutes a few basic action VFX's. If that concerns you " +
        "use the option to only mute them when using a crafting job, or consider using the do not mute crafting " +
        "sounds while on duty.";

    private delegate SoundData* PlayDelegate(SoundManager* self, byte* path, float volume, uint fade,
        float x, float y, float z, float speed, int a9, uint number, byte autoRelease,
        int category, byte a13, int midi, byte a15, byte defaultFade, byte positional, byte a18);
    private delegate SoundData* ClipDelegate(SoundManager* self, byte* path, float volume, uint fade,
        float x, float y, float z, float speed, int a9, uint number, byte autoRelease, byte a12);

    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly ICondition condition;
    private readonly IGameConfig gameConfig;
    private readonly Config config;
    private readonly Hook<PlayDelegate> playHook;
    private readonly Hook<ClipDelegate> clipHook;
    private readonly object gate = new();
    private readonly List<string> recent = new();
    private bool open;
    private uint? silencedScene;
    private readonly Dictionary<nint, float> muted = new();   // sound -> volume to restore

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern void EnterCriticalSection(void* section);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern void LeaveCriticalSection(void* section);
    private volatile bool crafter, onDuty, inHousing;

    private static readonly string[] Defaults =
    {
        "craft",
        "sound/vfx/SE_VFX_common.scd/149",
        "sound/vfx/SE_VFX_common.scd/57",
        "sound/battle/live/SE_craft_cok_act_s_l.scd/0",
        "sound/vfx/live/SE_VFX_Live_action_success.scd/0",
        "sound/vfx/live/SE_VFX_Live_makeball_white.scd/0",
        "sound/vfx/live/SE_VFX_Live_makeball_red.scd/0",
    };
    private string search = "";

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IFramework framework,
                  IGameInteropProvider interop, IPluginLog log, ICondition condition, IGameConfig gameConfig)
    {
        this.condition = condition;
        this.gameConfig = gameConfig;
        (this.pi, this.commands, this.framework, this.log) = (pi, commands, framework, log);
        config = pi.GetPluginConfig() as Config ?? new Config();
        if (config.Version < 3)
        {
            config.CraftRules = config.CraftRules.Except(Defaults, StringComparer.OrdinalIgnoreCase).Distinct().ToList();
            config.OtherRules = config.OtherRules.Distinct().ToList();
            config.Version = 3;
            pi.SavePluginConfig(config);
        }
        playHook = interop.HookFromAddress<PlayDelegate>((nint)SoundManager.MemberFunctionPointers.PlaySound, OnPlay);
        clipHook = interop.HookFromAddress<ClipDelegate>((nint)SoundManager.MemberFunctionPointers.PlayClipSound, OnClip);
        playHook.Enable();
        clipHook.Enable();
        framework.Update += OnUpdate;
        commands.AddHandler("/quiet", new CommandInfo((_, _) => open = !open) { HelpMessage = "Open Quiet Eorzea" });
        pi.UiBuilder.Draw += Draw;
        pi.UiBuilder.OpenMainUi += Show;
        pi.UiBuilder.OpenConfigUi += Show;
    }

    public void Dispose()
    {
        pi.UiBuilder.OpenConfigUi -= Show;
        pi.UiBuilder.OpenMainUi -= Show;
        pi.UiBuilder.Draw -= Draw;
        commands.RemoveHandler("/quiet");
        framework.Update -= OnUpdate;
        playHook.Dispose();
        clipHook.Dispose();
        framework.RunOnFrameworkThread(() => { RestoreBgm(); Sweep(true); ApplyAmbient(false); });
    }

    private void Show() => open = true;

    // Records the sound and says whether it should be silent.
    private bool Block(byte* path, uint number)
    {
        try
        {
            if (path == null) return false;
            var file = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)path) ?? "";
            var key = $"{file}/{number}";
            if (config.Listen) Remember(key, true);
            return Muted(file, key);
        }
        catch (Exception e) { log.Error(e, "Sound filter failed"); return false; }
    }

    private bool Muted(string file, string key)
    {
        lock (gate)
        {
            bool Hit(string r) => key.Equals(r, StringComparison.OrdinalIgnoreCase) ||
                                  file.Contains(r, StringComparison.OrdinalIgnoreCase);
            if (config.MuteBgm && config.MuteHousingBgm && file.StartsWith("music/", StringComparison.OrdinalIgnoreCase)) return true;
            var craft = config.MuteCrafting && (!config.OnlyOnCraftingJob || crafter) && !(config.NotOnDuty && onDuty);
            if (craft && (Defaults.Any(Hit) || config.CraftRules.Any(Hit))) return true;
            if ((config.MuteCrystals || config.MuteAmbient) && Hit(Crystal)) return true;
            if (config.MuteAmbient && config.AmbientRules.Any(Hit)) return true;
            if (config.MuteOutdoor && config.OutdoorRules.Any(Hit)) return true;
            // Placed objects load their sounds from bgcommon/sound, so silence that folder on housing plots.
            if (config.MuteHousingItems && ((inHousing && file.StartsWith("bgcommon/sound/", StringComparison.OrdinalIgnoreCase)
                    && !file.Contains(Crystal, StringComparison.OrdinalIgnoreCase)) || config.HousingRules.Any(Hit))) return true;
            return config.MuteOther && config.OtherRules.Any(Hit);
        }
    }

    private SoundData* OnPlay(SoundManager* self, byte* path, float volume, uint fade, float x, float y, float z,
        float speed, int a9, uint number, byte autoRelease, int category, byte a13, int midi, byte a15,
        byte defaultFade, byte positional, byte a18)
        => playHook.Original(self, path, Block(path, number) ? 0f : volume, fade, x, y, z, speed, a9, number,
            autoRelease, category, a13, midi, a15, defaultFade, positional, a18);

    private SoundData* OnClip(SoundManager* self, byte* path, float volume, uint fade, float x, float y, float z,
        float speed, int a9, uint number, byte autoRelease, byte a12)
        => clipHook.Original(self, path, Block(path, number) ? 0f : volume, fade, x, y, z, speed, a9, number,
            autoRelease, a12);

    private void OnUpdate(IFramework _)
    {
        // Job ids 8-15 are the Disciples of the Hand, Carpenter to Culinarian.
        var player = PlayerState.Instance();
        crafter = player != null && player->CurrentClassJobId is >= 8 and <= 15;
        onDuty = condition[ConditionFlag.BoundByDuty] || condition[ConditionFlag.BoundByDuty56] ||
                 condition[ConditionFlag.BoundByDuty95];
        var housing = HousingManager.Instance();
        inHousing = housing != null && (housing->IsInside() || housing->IsOutside());
        ApplyAmbient(config.MuteOutdoor);
        Sweep(false);
        if (!config.MuteBgm) { RestoreBgm(); return; }
        // Lower scene numbers win. Silencing scene 0 also covers housing and orchestrion music.
        var target = config.MuteHousingBgm ? 0u : Scene;
        if (silencedScene != target) RestoreBgm();
        var bgm = BGMSystem.Instance();
        if (bgm == null || bgm->Scenes.Count <= target) return;
        if (bgm->Scenes[(int)target].BgmId != Silence) BGMSystem.SetBGM(Silence, target);
        silencedScene = target;
    }

    // Walks every sound that is playing now, so loops that already started are covered too.
    private void Sweep(bool restoreAll)
    {
        var manager = SoundManager.Instance();
        if (manager == null) return;
        EnterCriticalSection(&manager->CriticalSection);
        try
        {
            var seen = new HashSet<nint>();
            var count = 0;
            for (var s = (ISoundData*)manager->ActiveSoundDataListHead; s != null && count++ < 2000; s = s->Next)
            {
                var name = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)(byte*)s->GetFileName());
                if (name == null) continue;
                var key = $"{name}/{s->GetSoundNumber()}";
                if (config.Listen) Remember(key, false);
                var id = (nint)s;
                seen.Add(id);
                if (!restoreAll && Muted(name, key))
                {
                    var volume = s->GetVolume();
                    if (volume <= 0 && muted.ContainsKey(id)) continue;
                    muted[id] = volume > 0 ? volume : 1f;
                    s->SetVolume(0, 0);
                }
                else if (muted.Remove(id, out var old)) s->SetVolume(old, 0);
            }
            foreach (var id in muted.Keys.Where(k => !seen.Contains(k)).ToList()) muted.Remove(id);
        }
        catch (Exception e) { log.Error(e, "Sound sweep failed"); }
        finally { LeaveCriticalSection(&manager->CriticalSection); }
    }

    private void Remember(string key, bool moveToTop)
    {
        lock (gate)
        {
            if (!moveToTop && recent.Contains(key)) return;
            recent.Remove(key);
            recent.Insert(0, key);
            if (recent.Count > 60) recent.RemoveAt(60);
        }
    }

    // Ticks the game's own Ambient Sounds mute, and puts it back afterwards.
    private void ApplyAmbient(bool mute)
    {
        if (!mute && config.AmbientMuteBefore == null) return;
        if (!gameConfig.TryGet(SystemConfigOption.IsSndEnv, out bool current)) return;
        if (mute)
        {
            if (config.AmbientMuteBefore == null) { config.AmbientMuteBefore = current; Save(); }
            if (!current) gameConfig.Set(SystemConfigOption.IsSndEnv, true);
        }
        else
        {
            gameConfig.Set(SystemConfigOption.IsSndEnv, config.AmbientMuteBefore!.Value);
            config.AmbientMuteBefore = null;
            Save();
        }
    }

    private void RestoreBgm()
    {
        if (silencedScene is not { } scene) return;
        var bgm = BGMSystem.Instance();
        if (bgm != null) bgm->ResetBGM(scene);
        silencedScene = null;
    }

    private void Save() => pi.SavePluginConfig(config);

    private static readonly Vector4 Gold = new(0.93f, 0.79f, 0.45f, 1);

    private void Draw()
    {
        if (!open) return;
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.05f, 0.07f, 0.13f, 0.97f));
        ImGui.PushStyleColor(ImGuiCol.TitleBgActive, new Vector4(0.14f, 0.18f, 0.34f, 1));
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.2f, 0.26f, 0.47f, 1));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.3f, 0.38f, 0.65f, 1));
        ImGui.PushStyleColor(ImGuiCol.Header, new Vector4(0.17f, 0.22f, 0.4f, 1));
        ImGui.PushStyleColor(ImGuiCol.CheckMark, Gold);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 10f);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 6f);
        ImGui.SetNextWindowSize(new Vector2(560, 620), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("Quiet Eorzea", ref open))
        {
            Banner();
            ImGui.Spacing();
            if (ImGui.CollapsingHeader("Main BGM"))
            {
                Toggle("Mute game BGM", ref config.MuteBgm);
                Child("Also mute estate, housing and orchestrion BGM", ref config.MuteHousingBgm, config.MuteBgm);
            }
            if (ImGui.CollapsingHeader("Ambient Noises"))
            {
                Toggle("Mute aetheryte crystals only", ref config.MuteCrystals);
                Toggle("Mute annoying ambient noises (crystals + your list)", ref config.MuteAmbient);
                lock (gate) Rules("Your ambient noises", config.AmbientRules);
                Toggle("Mute noisy housing items (waterfalls, fountains etc.)", ref config.MuteHousingItems);
                lock (gate) Rules("Your extra housing noises", config.HousingRules);
                Toggle("Mute all world ambience (wind, birds, sea, crowds)", ref config.MuteOutdoor);
                lock (gate) Rules("Your extra outdoor noises", config.OutdoorRules);
                ImGui.TextWrapped("Add teleport areas and other noises from the list in Other Sounds.");
            }
            if (ImGui.CollapsingHeader("Crafting"))
            {
                Toggle("Mute ALL crafting noises", ref config.MuteCrafting);
                Child("Only mute them when using a crafting job", ref config.OnlyOnCraftingJob, config.MuteCrafting);
                Child("Do not mute crafting sounds while on duty", ref config.NotOnDuty, config.MuteCrafting);
                lock (gate) Rules("Your extra crafting sounds", config.CraftRules);
            }
            if (ImGui.CollapsingHeader("Other Sounds"))
            {
                Toggle("Mute my other blocked sounds", ref config.MuteOther);
                lock (gate) Rules("Other blocked sounds", config.OtherRules);
                Toggle("Listen for new sounds", ref config.Listen);
                if (config.Listen) Recent();
            }
            NoteBox();
            Footer();
        }
        ImGui.End();
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(6);
    }

    private void Banner()
    {
        var width = ImGui.GetContentRegionAvail().X;
        var p = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(p, p + new Vector2(width, 90), 0xFF4A2A1E, 10f);
        draw.AddRect(p + new Vector2(4, 4), p + new Vector2(width - 4, 86), 0xFF73C9ED, 8f);
        draw.AddCircleFilled(p + new Vector2(48, 45), 24, 0xFFB0E4F5, 32);
        draw.AddCircleFilled(p + new Vector2(58, 38), 21, 0xFF4A2A1E, 32);
        draw.AddText(p + new Vector2(95, 28), 0xFF73C9ED, "Q U I E T   E O R Z E A");
        draw.AddText(p + new Vector2(95, 50), 0xFFE0D0C8, "Shh... enjoy the silence.");
        ImGui.Dummy(new Vector2(width, 90));
    }

    private void NoteBox()
    {
        ImGui.Spacing();
        var width = ImGui.GetContentRegionAvail().X;
        var text = ImGui.CalcTextSize(Note, false, width - 28);
        var p = ImGui.GetCursorScreenPos();
        var size = new Vector2(width, text.Y + 24);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(p, p + size, 0xFF4A2A1E, 10f);
        draw.AddRect(p + new Vector2(4, 4), p + size - new Vector2(4, 4), 0xFF73C9ED, 8f);
        var start = ImGui.GetCursorPos();
        ImGui.SetCursorPos(start + new Vector2(14, 12));
        ImGui.PushTextWrapPos(start.X + width - 14);
        ImGui.TextUnformatted(Note);
        ImGui.PopTextWrapPos();
        ImGui.SetCursorPos(start);
        ImGui.Dummy(size);
    }

    private void Footer()
    {
        var bottom = ImGui.GetWindowHeight() - ImGui.GetTextLineHeight() - 10;
        ImGui.SetCursorPosY(Math.Max(ImGui.GetCursorPosY() + 6, bottom));
        ImGui.TextDisabled("Quiet Eorzea | v0.9 | by Emiix");
    }

    private void Toggle(string label, ref bool value)
    {
        if (ImGui.Checkbox(label, ref value)) Save();
    }

    private void Child(string label, ref bool value, bool enabled)
    {
        ImGui.Indent();
        ImGui.BeginDisabled(!enabled);
        Toggle(label, ref value);
        ImGui.EndDisabled();
        ImGui.Unindent();
    }

    private void Recent()
    {
        ImGui.Separator();
        ImGui.InputText("Search recent sounds", ref search, 100);
        if (ImGui.BeginChild("recent", new Vector2(0, 220)))
        {
            string[] list;
            lock (gate) list = recent.Where(r => r.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var r in list)
            {
                if (ImGui.SmallButton($"Craft##{r}")) Add(config.CraftRules, r);
                ImGui.SameLine();
                if (ImGui.SmallButton($"Ambient##{r}")) Add(config.AmbientRules, r);
                ImGui.SameLine();
                if (ImGui.SmallButton($"Housing##{r}")) Add(config.HousingRules, r);
                ImGui.SameLine();
                if (ImGui.SmallButton($"Outdoor##{r}")) Add(config.OutdoorRules, r);
                ImGui.SameLine();
                if (ImGui.SmallButton($"Other##{r}")) Add(config.OtherRules, r);
                ImGui.SameLine();
                ImGui.TextUnformatted(r);
            }
        }
        ImGui.EndChild();
    }

    private void Add(List<string> rules, string rule)
    {
        lock (gate) if (!rules.Contains(rule)) rules.Add(rule);
        Save();
    }

    private void Rules(string title, List<string> rules)
    {
        if (!ImGui.TreeNode($"{title} ({rules.Count})###{title}")) return;
        for (var i = rules.Count - 1; i >= 0; i--)
        {
            if (ImGui.SmallButton($"Remove##{title}{i}")) { rules.RemoveAt(i); Save(); continue; }
            ImGui.SameLine();
            ImGui.TextUnformatted(rules[i]);
        }
        ImGui.TreePop();
    }
}
