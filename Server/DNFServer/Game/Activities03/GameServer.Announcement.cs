#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

// 进城公告: 服务端 N488 系统提示逐行下发, 不改 PVF。
// 小酱油/幸运勇士是客户端 PVF 常驻按钮, 点击在本地开官网,
// 服务端收不到请求、拦截不了; 改以城镇聊天「公告」随时重看。
// 公告内容存 state/announcement.txt, 一行一条, 改完下次进城生效,
// 不用改代码不用重启; 文件清空即停用公告。
public sealed partial class GameServer
{
    internal static readonly string[] DefaultAnnouncementLines =
    {
        "【服务器公告】城镇聊天输入「公告」可随时重看本公告。",
        "成长加速：先输入「参加成长加速」报名，再输入两次「转换成长加速」确认转换（60 秒内第二次生效，满级前无法转回剧情）。",
        "成长加速：等级礼包到级自动寄邮箱；95-99 级指引门点不动时，城镇聊天输入「前往指引」直达入口。",
        "决斗任务：鹰吉/风铃在本版不会显示不用找人。广场或决斗大厅普通聊天输入「鹰吉请教」或「决斗请教」完成会面（繁简都认）。",
        "决斗任务：爱莎旁输入「决斗接取/决斗挑战/决斗交付」，修炼、进阶、勇士、单挑、擂台、配合、个人同理（名称加接取/挑战/交付）。",
        "决斗任务：爱莎旁输入「爱莎指引」看全部决斗任务说明；胜点/段位达标的任务也可直接在任务面板交付。",
        "公会：城镇聊天输入「公会帮助」看公会指令；新角色创建即自动加入满级公会。",
        "冒险团成长胶囊：1-99 级角色城镇聊天输入「领取成长胶囊」领取（原生按钮灰掉/名望不足时用此指令，充能不丢）。",
    };

    internal static string[] NormalizeAnnouncementLines(string[]? lines) =>
        (lines ?? Array.Empty<string>())
            .Select(line => (line ?? "").Trim())
            .Where(line => line.Length != 0)
            .Select(line => line.Length > 120 ? line[..120] : line)
            .Take(12)
            .ToArray();

    private string[] AnnouncementLines()
    {
        string path = Path.Combine(_store.StateDir, "announcement.txt");
        try
        {
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(_store.StateDir);
                File.WriteAllLines(path, DefaultAnnouncementLines);
                return DefaultAnnouncementLines;
            }
            return NormalizeAnnouncementLines(File.ReadAllLines(path));
        }
        catch (Exception e)
        {
            _log.Write("DIAG announcement-read-failed " + e.GetType().Name);
            return DefaultAnnouncementLines;
        }
    }

    private async Task PublishAnnouncementAsync(Stream stream, GameSession s, bool force = false)
    {
        if (s.Selected == null || s.Phase != "Town" || DuelChannel(s)) return;
        if (!force && s.AnnouncementShownCharacter == s.Selected.Id) return;
        string[] lines = AnnouncementLines();
        if (lines.Length == 0) return;
        s.AnnouncementShownCharacter = s.Selected.Id;
        foreach (string line in lines)
            await ActivityTextAsync(stream, s, line);
        await ActivityTextAsync(stream, s, "公告 · 以上指令在城镇普通聊天输入即可，输入「公告」随时重看。", shortNotice: true);
        _log.Write($"DIAG announcement char={s.Selected.Id} lines={lines.Length} force={force}");
    }

    private async Task<bool> TryAnnouncementChatAsync(Stream stream, GameSession s, byte[] body)
    {
        if (body.Length < 17 || body[0] is not (2 or 3) || s.Phase != "Town" ||
            !CurrentPlayer(s) || DuelChannel(s)) return false;
        int at = 7;
        if (!NativeSocialText.Read(body, ref at, 8, out string text) || at != body.Length ||
            text is not ("公告" or "公告框" or "查看公告" or "服务器公告" or "指令" or "指令帮助" or "指令说明"))
            return false;
        await PublishAnnouncementAsync(stream, s, force: true);
        return true;
    }

    internal static string AnnouncementSelfTest()
    {
        void Assert(bool ok, string name)
        {
            if (!ok) throw new InvalidDataException("announcement-selftest " + name);
        }
        Assert(DefaultAnnouncementLines.Any(l => l.Contains("转换成长加速")), "growth-command");
        Assert(DefaultAnnouncementLines.Any(l => l.Contains("鹰吉请教")), "duel-meet");
        Assert(DefaultAnnouncementLines.Any(l => l.Contains("决斗交付")), "duel-deliver");
        Assert(!DefaultAnnouncementLines.Any(l => l.Contains("105武器盒")), "no-sanctuary-weapon-box");
        Assert(NormalizeAnnouncementLines(new[] { "  一  ", "", "二" }).SequenceEqual(new[] { "一", "二" }), "normalize");
        Assert(NormalizeAnnouncementLines(Enumerable.Range(0, 20).Select(i => "行" + i).ToArray()).Length == 12, "cap-lines");
        Assert(NormalizeAnnouncementLines(new[] { new string('字', 200) })[0].Length == 120, "cap-length");
        return "announcement-selftest PASS lines=" + DefaultAnnouncementLines.Length;
    }
}
