#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace FreshRoot;

// 拾取播报（移植自 dof100service GM 控制台拾取播报页，2026-12-26）：
// 玩家在副本中拾取到达到设定品级的物品时，以世界喇叭（N118 纯文本 /
// N358 带物品链接）向全服在线角色播报。设定存 state/pickup-broadcast.json，
// GM 工作台经 gm-http 通道读写，保存后立即生效不需重启。
// 品级：神器 3 / 史诗 4 / 勇者 5 / 传说 6 / 神话 7；金币不播报。
// 发送人用系统编号 65534（dof LocalMegaphonePackets.System 同法），
// 客户端见到发送人是自己会扣背包喇叭，系统编号不会分配给角色。
public sealed partial class GameServer
{
    internal sealed class PickupBroadcastSettings
    {
        public bool Enabled { get; set; } = true;
        public bool Link { get; set; } = true;
        public bool Artifact { get; set; }        // 神器 品级 3
        public bool EpicBrave { get; set; } = true; // 史诗/勇者 品级 4-5
        public bool Legend { get; set; } = true;    // 传说 品级 6
        public bool Mythic { get; set; } = true;    // 神话 品级 7
        public string Template { get; set; } =
            "恭喜玩家 {player} 在副本 [{dungeon}·{difficulty}] 中获得 [{item}]";
        public bool LoginEnabled { get; set; } = true; // 上线喇叭播报
        public string LoginTemplate { get; set; } =
            "玩家 {player}（Lv.{level}）上线了";

        internal bool RarityEnabled(int rarity) => rarity switch
        {
            3 => Artifact,
            4 or 5 => EpicBrave,
            6 => Legend,
            7 => Mythic,
            _ => false,
        };
    }

    internal sealed record PickupBroadcastEntry(
        string Time, string Player, string Item, long ItemId, int Rarity,
        string Dungeon, string Difficulty, string Form, int Delivered, string Text);

    private readonly object _pickupBroadcastGate = new();
    private PickupBroadcastSettings? _pickupBroadcastSettings;
    private readonly List<PickupBroadcastEntry> _pickupBroadcastRecent = new();
    private static Dictionary<int, string>? _pickupItemNames;
    private static readonly object _pickupItemNamesGate = new();

    private string PickupBroadcastPath =>
        Path.Combine(_store.StateDir, "pickup-broadcast.json");

    internal PickupBroadcastSettings PickupBroadcastLoad()
    {
        lock (_pickupBroadcastGate)
        {
            if (_pickupBroadcastSettings != null) return _pickupBroadcastSettings;
            var settings = new PickupBroadcastSettings();
            try
            {
                if (File.Exists(PickupBroadcastPath))
                {
                    var loaded = JsonSerializer.Deserialize<PickupBroadcastSettings>(
                        File.ReadAllText(PickupBroadcastPath));
                    if (loaded != null) settings = loaded;
                }
            }
            catch (Exception ex)
            {
                _log.Write("DIAG pickup-broadcast-read-failed " + ex.GetType().Name);
            }
            if (string.IsNullOrWhiteSpace(settings.Template))
                settings.Template = new PickupBroadcastSettings().Template;
            if (string.IsNullOrWhiteSpace(settings.LoginTemplate))
                settings.LoginTemplate = new PickupBroadcastSettings().LoginTemplate;
            _pickupBroadcastSettings = settings;
            return settings;
        }
    }

    internal object PickupBroadcastStatus()
    {
        var s = PickupBroadcastLoad();
        PickupBroadcastEntry[] recent;
        lock (_pickupBroadcastGate) recent = _pickupBroadcastRecent.ToArray();
        return new
        {
            enabled = s.Enabled,
            link = s.Link,
            artifact = s.Artifact,
            epicBrave = s.EpicBrave,
            legend = s.Legend,
            mythic = s.Mythic,
            template = s.Template,
            loginEnabled = s.LoginEnabled,
            loginTemplate = s.LoginTemplate,
            recent = recent.Select(e => new
            {
                time = e.Time, player = e.Player, item = e.Item, itemId = e.ItemId,
                rarity = e.Rarity, dungeon = e.Dungeon, difficulty = e.Difficulty,
                form = e.Form, delivered = e.Delivered, text = e.Text,
            }).ToArray(),
        };
    }

    internal object PickupBroadcastUpdate(JsonElement payload)
    {
        var s = PickupBroadcastLoad();
        bool ReadBool(string key, bool keep) =>
            payload.TryGetProperty(key, out var v) &&
            v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.GetBoolean() : keep;
        lock (_pickupBroadcastGate)
        {
            s.Enabled = ReadBool("enabled", s.Enabled);
            s.Link = ReadBool("link", s.Link);
            s.Artifact = ReadBool("artifact", s.Artifact);
            s.EpicBrave = ReadBool("epicBrave", s.EpicBrave);
            s.Legend = ReadBool("legend", s.Legend);
            s.Mythic = ReadBool("mythic", s.Mythic);
            s.LoginEnabled = ReadBool("loginEnabled", s.LoginEnabled);
            if (payload.TryGetProperty("loginTemplate", out var lt) &&
                lt.ValueKind == JsonValueKind.String)
            {
                string loginTemplate = (lt.GetString() ?? "").Trim();
                if (loginTemplate.Length == 0 || loginTemplate.Length > 200)
                    throw new InvalidDataException("上线播报模板不能为空且最多 200 字。");
                if (!loginTemplate.Contains("{player}"))
                    throw new InvalidDataException("上线播报模板需保留 {player} 占位符。");
                s.LoginTemplate = loginTemplate;
            }
            if (payload.TryGetProperty("template", out var t) &&
                t.ValueKind == JsonValueKind.String)
            {
                string template = (t.GetString() ?? "").Trim();
                if (template.Length == 0 || template.Length > 200)
                    throw new InvalidDataException("播报模板不能为空且最多 200 字。");
                if (s.Link && !template.Contains("[{item}]"))
                    throw new InvalidDataException("启用物品链接时模板中需保留 [{item}]。");
                if (!template.Contains("{item}"))
                    throw new InvalidDataException("播报模板需保留 {item} 占位符。");
                s.Template = template;
            }
            Directory.CreateDirectory(_store.StateDir);
            File.WriteAllText(PickupBroadcastPath, JsonSerializer.Serialize(s,
                new JsonSerializerOptions { WriteIndented = true }));
            _log.Write($"GM pickup-broadcast-update enabled={s.Enabled} link={s.Link} " +
                       $"artifact={s.Artifact} epicBrave={s.EpicBrave} legend={s.Legend} mythic={s.Mythic} login={s.LoginEnabled}");
        }
        return PickupBroadcastStatus();
    }

    // 物品名：服务端无完整名称表，读 state/CN100.Items.gz（GM 工作台同源
    // PVF 索引）懒加载缓存；读不到时以「物品{id}」播报，不挡拾取。
    internal string PickupItemName(long item)
    {
        if (item <= 0 || item > int.MaxValue) return "物品" + item;
        lock (_pickupItemNamesGate)
        {
            if (_pickupItemNames == null)
            {
                var map = new Dictionary<int, string>();
                try
                {
                    string? path = new[]
                    {
                        Path.Combine(_store.StateDir, "CN100.Items.gz"),
                        Path.Combine(_store.StateDir, "..", "CN100.Items.gz"),
                    }.FirstOrDefault(File.Exists);
                    if (path != null)
                    {
                        using var fs = File.OpenRead(path);
                        using var gz = new GZipStream(fs, CompressionMode.Decompress);
                        using var sr = new StreamReader(gz);
                        sr.ReadLine(); // header
                        string? line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (line.Length < 4 || line == "END") continue;
                            try
                            {
                                using var doc = JsonDocument.Parse(line);
                                var root = doc.RootElement;
                                if (!root.TryGetProperty("id", out var idEl) ||
                                    !idEl.TryGetInt32(out int id) || id <= 0) continue;
                                string name = root.TryGetProperty("name", out var nEl)
                                    ? (nEl.GetString() ?? "").Trim() : "";
                                if (name.Length > 0 && !map.ContainsKey(id)) map[id] = name;
                            }
                            catch { /* skip malformed catalog lines */ }
                        }
                    }
                    _log.Write($"DIAG pickup-broadcast item-names={map.Count}");
                }
                catch (Exception ex)
                {
                    _log.Write("DIAG pickup-broadcast item-names-failed " + ex.GetType().Name);
                }
                _pickupItemNames = map;
            }
            return _pickupItemNames.TryGetValue((int)item, out var found)
                ? found : "物品" + item;
        }
    }

    internal static string PickupDifficultyName(byte difficulty) => difficulty switch
    {
        0 => "普通级",
        1 => "冒险级",
        2 => "勇士级",
        3 => "王者级",
        4 => "地狱级",
        _ => "难度" + difficulty,
    };

    internal static string PickupDungeonName(uint dungeon) => dungeon switch
    {
        100000151u or 100000197u => "智慧的引导",
        100002511u or 100002512u => "风暴航路",
        _ => "副本" + dungeon,
    };

    internal static string RenderPickupTemplate(string template, string player,
        string dungeon, string difficulty, string item) =>
        template.Replace("{player}", player)
                .Replace("{dungeon}", dungeon)
                .Replace("{difficulty}", difficulty)
                .Replace("{item}", item);

    // 206B 物品链接行（dof LocalMegaphonePackets.ReadLink 栏位 + 测试向量）：
    // U32 颜色、U32 物品ID、U32 品级种子、U8 强化、U8 0、U16 耐久、
    // 181B 0、U32 FFFFFFFF、5B 0。
    internal static byte[] PickupLinkRow(long item, int rarity)
    {
        var row = new byte[206];
        uint color = rarity switch
        {
            3 => 0xffff00ffu, // 神器粉
            4 => 0xffffb400u, // 史诗橙
            5 => 0xffffb400u, // 勇者
            6 => 0xff66aaffu, // 传说
            7 => 0xffff66aau, // 神话
            _ => 0xffffffffu,
        };
        BitConverter.GetBytes(color).CopyTo(row, 0);
        BitConverter.GetBytes((uint)item).CopyTo(row, 4);
        BitConverter.GetBytes(100u).CopyTo(row, 8); // 品级种子（新掉落满品级）
        row[12] = 0; // 强化 0
        ushort durability = item is > 0 and <= int.MaxValue
            ? (ushort)Math.Clamp(RepairCatalog.MaxDurability((int)item), 0, ushort.MaxValue)
            : (ushort)0;
        BitConverter.GetBytes(durability).CopyTo(row, 14);
        BitConverter.GetBytes(uint.MaxValue).CopyTo(row, 197);
        return row;
    }

    // 世界喇叭包：kind 11、group U16、channel U8、actor U16、发送人名 DSTR、
    // 正文 DSTR、[U8 链接数 + 206B 行]、冒险团名 DSTR（dof Notice 版式，
    // 与我们 HornSpeech 逐字节一致，team 空字符串改系统播报）。
    private byte[]? PickupBroadcastPacket(GameSession viewer, string text, byte[]? links)
    {
        var channel = ChannelGroupId(viewer);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((byte)11);
        w.Write(channel.Group);
        w.Write((byte)0);
        w.Write(channel.Id);
        w.Write((ushort)(ushort.MaxValue - 1)); // 系统编号，不扣喇叭
        if (!NativeSocialText.Write(w, "系统播报", 29) ||
            !NativeSocialText.Write(w, text, 511, allowDel: links != null))
            return null;
        if (links != null) w.Write(links);
        if (!NativeSocialText.Write(w, "系统播报", 29)) return null;
        return ms.ToArray();
    }

    internal async Task<object> PickupBroadcastSendAsync(
        string player, long item, int rarity, string dungeon, string difficulty,
        bool test = false)
    {
        var settings = PickupBroadcastLoad();
        string itemName = test ? "测试物品" : PickupItemName(item);
        string plain = RenderPickupTemplate(settings.Template, player, dungeon,
            difficulty, itemName);
        // 链接版正文：首字节 0x7f 标记，[{item}] 换成 0x7f[物品名]0x7f
        // （dof LinkedText 格式）；测试播报走纯文本（截图形式栏「纯文本」）。
        bool linked = settings.Link && !test && item > 0;
        string text = plain;
        byte[]? links = null;
        if (linked)
        {
            string withMarker = settings.Template
                .Replace("{player}", player)
                .Replace("{dungeon}", dungeon)
                .Replace("{difficulty}", difficulty)
                .Replace("[{item}]", "\u007f[" + itemName + "]\u007f")
                .Replace("{item}", "\u007f[" + itemName + "]\u007f");
            text = "\u007f" + withMarker;
            links = new byte[1 + 206];
            links[0] = 1;
            PickupLinkRow(item, rarity).CopyTo(links, 1);
        }
        ushort op = linked ? (ushort)358 : (ushort)118;
        int delivered = 0;
        foreach (var viewer in _online.Values.Distinct().ToArray())
        {
            if (viewer.Stream == null || !CurrentPlayer(viewer) ||
                viewer.Selected == null || viewer.Phase is not ("Town" or "Dungeon"))
                continue;
            var packet = PickupBroadcastPacket(viewer, text, links);
            if (packet == null) continue;
            try
            {
                await SendToSessionAsync(viewer, 0, op, packet, "pickup-broadcast" + op);
                delivered++;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // 单个在线者断线不挡其他人播报。
            }
        }
        var entry = new PickupBroadcastEntry(
            DateTimeOffset.Now.ToString("MM-dd HH:mm:ss"), player, itemName, item,
            rarity, dungeon, difficulty, linked ? "物品链接" : "纯文本", delivered, plain);
        lock (_pickupBroadcastGate)
        {
            _pickupBroadcastRecent.Insert(0, entry);
            if (_pickupBroadcastRecent.Count > 50)
                _pickupBroadcastRecent.RemoveRange(50, _pickupBroadcastRecent.Count - 50);
        }
        _log.Write($"DIAG pickup-broadcast player={player} item={item} rarity={rarity} " +
                   $"linked={linked} delivered={delivered} test={test}");
        return new { delivered, text = plain, form = entry.Form };
    }

    // 副本拾取成功后呼叫（HandleDungeonPickupAsync 落点）：金币不播、
    // 品级未达设定不播、总开关关闭不播。播报失败绝不挡拾取入帐。
    internal async Task MaybePickupBroadcastAsync(GameSession s, DungeonGroundDrop drop)
    {
        try
        {
            if (drop.Item <= 0 || s.Selected == null) return;
            var settings = PickupBroadcastLoad();
            if (!settings.Enabled) return;
            int rarity = KnownItemRarity(drop.Item);
            if (!settings.RarityEnabled(rarity)) return;
            await PickupBroadcastSendAsync(s.Selected.Name, drop.Item, rarity,
                PickupDungeonName(s.DungeonId),
                PickupDifficultyName(s.DungeonDifficulty));
        }
        catch (Exception ex)
        {
            _log.Write("DIAG pickup-broadcast-failed " + ex.GetType().Name);
        }
    }

    internal static string RenderLoginTemplate(string template, string player, int level) =>
        template.Replace("{player}", player).Replace("{level}", level.ToString());

    // 上线播报：角色登录进城完成后世界喇叭通知其他在线玩家（不发给
    // 本人），每 session 每角色一次；开关/模板在 GM 工作台拾取播报页。
    internal async Task MaybeLoginBroadcastAsync(GameSession s)
    {
        try
        {
            if (s.Selected == null || s.Phase != "Town" || DuelChannel(s)) return;
            if (s.LoginBroadcastCharacter == s.Selected.Id) return;
            s.LoginBroadcastCharacter = s.Selected.Id;
            var settings = PickupBroadcastLoad();
            if (!settings.LoginEnabled) return;
            string text = RenderLoginTemplate(settings.LoginTemplate,
                s.Selected.Name, s.Selected.Level);
            int delivered = 0;
            foreach (var viewer in _online.Values.Distinct().ToArray())
            {
                if (viewer == s || viewer.Stream == null || !CurrentPlayer(viewer) ||
                    viewer.Selected == null || viewer.Phase is not ("Town" or "Dungeon"))
                    continue;
                var packet = PickupBroadcastPacket(viewer, text, null);
                if (packet == null) continue;
                try
                {
                    await SendToSessionAsync(viewer, 0, 118, packet, "login-broadcast118");
                    delivered++;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            }
            _log.Write($"DIAG login-broadcast player={s.Selected.Name} delivered={delivered}");
        }
        catch (Exception ex)
        {
            _log.Write("DIAG login-broadcast-failed " + ex.GetType().Name);
        }
    }

    internal async Task<object> PickupBroadcastTestAsync() =>
        await PickupBroadcastSendAsync("测试玩家（测试）", 0, -1,
            "测试副本", "普通级", test: true);

    internal static string PickupBroadcastSelfTest()
    {
        var checks = new List<(string Name, bool Ok)>();
        void Check(string name, bool ok) => checks.Add((name, ok));
        var s = new PickupBroadcastSettings();
        Check("default-enabled", s.Enabled && s.Link);
        Check("default-rarities", !s.RarityEnabled(3) && s.RarityEnabled(4) &&
              s.RarityEnabled(5) && s.RarityEnabled(6) && s.RarityEnabled(7) &&
              !s.RarityEnabled(2) && !s.RarityEnabled(-1));
        Check("template", RenderPickupTemplate(s.Template, "甲", "智慧的引导",
              "普通级", "某史诗") ==
              "恭喜玩家 甲 在副本 [智慧的引导·普通级] 中获得 [某史诗]");
        Check("difficulty", PickupDifficultyName(0) == "普通级" &&
              PickupDifficultyName(4) == "地狱级");
        Check("dungeon-name", PickupDungeonName(100000151u) == "智慧的引导");
        Check("login-default", s.LoginEnabled &&
              RenderLoginTemplate(s.LoginTemplate, "甲", 100) == "玩家 甲（Lv.100）上线了");
        var row = PickupLinkRow(10114, 4);
        Check("link-row", row.Length == 206 &&
              BitConverter.ToUInt32(row, 4) == 10114u &&
              BitConverter.ToUInt32(row, 197) == uint.MaxValue);
        int failed = checks.Count(c => !c.Ok);
        return $"pickup-broadcast-selftest {(failed == 0 ? "PASS" : "FAIL")} " +
               string.Join(" ", checks.Select(c => $"{c.Name}={(c.Ok ? 1 : 0)}"));
    }
}
