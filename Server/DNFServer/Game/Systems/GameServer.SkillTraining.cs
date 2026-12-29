using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
namespace FreshRoot;
public sealed partial class GameServer
{
    private async Task SendLevelUpSkillsAsync(Stream stream, GameSession s)
    {
        var row = s.Selected;
        if (row == null) return;
        int sp = (int)CharStore.AvailableSp(row);
        int tp = CharStore.AvailableTp(row);
        var skills = SkillList(s);
        byte[] packet = s.Phase == "Town" ? Packets.SkillInfoTown(sp,skills,tp) : Packets.SkillInfo(sp,skills,tp);
        await SendAsync(stream,s,0,19,packet,"level-skills19");
    }

    // Skill management is also available in the free-duel lobby; combat rounds remain excluded.
    private static bool CanManageSkills(GameSession s) => s.Phase is "Town" or "DuelLobby";

    private async Task HandleDuelSkillResetAsync(Stream stream, GameSession s, byte[] body)
    {
        bool valid = s.Selected != null && s.Account == s.Selected.AccountId && s.Phase == "DuelLobby" && body.Length == 2 && body[0] <= 1 && body[1] <= 1;
        var updated = valid ? _store.ResetDuelLearnedSkills(s.Account!, s.Selected!) : null;
        if (updated != null) ApplyTicketRow(s, updated);
        if (s.Selected != null)
            await SendAsync(stream, s, 0, 19, Packets.SkillInfoTown(AvailableSp(s, s.Selected.Level), SkillList(s), AvailableTp(s)), "skill483-snapshot19");
        await SendAsync(stream, s, 1, 483, updated != null ? new byte[] { 1, body[0], body[1] } : Packets.BuySkillFail(19), "skill483-reset");
        _log.Write($"DIAG skill483 reset id={s.Selected?.Id} accepted={updated != null} request={Convert.ToHexString(body)} sp={(s.Selected == null ? 0 : AvailableSp(s, s.Selected.Level))}");
    }

    private async Task HandleDuelSkillTrainingAsync(Stream stream, GameSession s, byte[] body)
    {
        async Task Fail(string why)
        {
            _log.Write("DIAG skill29 rejected " + why);
            await SendAsync(stream, s, 1, 29, Packets.BuySkillFail(217), "skill29-fail");
        }
        if (s.Selected == null || s.Account == null || s.Selected.AccountId != s.Account || s.Phase != "DuelLobby" || body.Length < 7)
        {
            await Fail("context/body");
            return;
        }
        var row = s.Selected;
        int tree = body[0], count = body[1];
        if ((tree != 0 && tree != 1 && tree != 255) || count < 1 || (body.Length != 3 + 4 * count && body.Length != 7 + 4 * count)) { await Fail("tree/length"); return; }
        int mode = body[2 + 4 * count];
        if (mode != 0 && mode != 1 && mode != 3) { await Fail("mode"); return; }
        var skills = CharStore.GetDuelSkills(row);
        var planned = new Dictionary<int, (int Level, int Slot)>(skills);
        bool autoAllocation = mode == 1 && body.Length == 7 + 4 * count;
        var changed = new List<(int Slot, int Skill, int Level)>();
        var used = skills.Values.Select(v => v.Slot).ToHashSet();
        long spDelta = 0; int tpDelta = 0; var seen = new HashSet<int>();
        bool includesPurchase = false;
        byte grow = CharStore.GetGrowType(row);
        int formOverride = DuelSkillRules.FormOverrideSkill(row.Job, grow);
        var floors = SkillBranches.Initial(grow, row.Level, row.Job, duel: true).ToDictionary(v => v[0], v => v[1]);
        var legacyFreeRanks = CharStore.DuelLegacyFreeRanks(row, skills);
        bool questDiscount = CharStore.GetCompletedQuests(row).Contains(SkillQuestDiscounts.QuestId);
        for (int i = 0; i < count; i++)
        {
            int at = 2 + 4 * i, id = body[at] | body[at + 1] << 8, refund = body[at + 2], n = body[at + 3];
            if (!seen.Add(id) || refund > 1 || n == 0) { await Fail("skill/direction"); return; }
            if (formOverride != 0 && id == formOverride)
            {
                if (autoAllocation) continue;
                await Fail("pve-only skill in duel");
                return;
            }
            var def = SkillBranches.Get(row.Job, id, grow);
            if (def == null) { await Fail("skill/direction"); return; }
            skills.TryGetValue(id, out var old);
            int target = old.Level + (refund == 1 ? -n : n);
            int floor = floors.TryGetValue(id, out var minimum) ? minimum : 0;
            if (target < floor) { await Fail($"rank bounds skill={id} target={target} floor={floor}"); return; }
            if (refund == 0)
            {
                int cap = SkillCatalog.Cap(def, DuelSkillRules.LearningLevel);
                if (target > cap) { await Fail($"rank bounds skill={id} target={target} cap={cap} level={DuelSkillRules.LearningLevel} grow={grow} tp={def.UsesTp}"); return; }
                includesPurchase = true;
            }
            int firstPaidRank = Math.Min(target, old.Level) + 1;
            if (legacyFreeRanks.Contains(id)) firstPaidRank = Math.Max(2, firstPaidRank);
            long cost = 0;
            for (int rank = firstPaidRank; rank <= Math.Max(target, old.Level); rank++)
                cost += SkillQuestDiscounts.Cost(row.Job, id, def, rank, questDiscount);
            if (refund == 1) cost = -cost;
            if (def.UsesTp) tpDelta += checked((int)cost); else spDelta += cost;
            int slot = skills.ContainsKey(id) ? old.Slot : SkillCatalog.AllocateSlot(used, def.Active);
            used.Add(slot);
            if (target == 0) planned.Remove(id); else planned[id] = (target, slot);
            changed.Add((slot, id, target));
        }
        foreach (var pair in planned)
        {
            var d = SkillBranches.Get(row.Job, pair.Key, grow);
            if (d == null) continue;
            for (int i = 0; i + 1 < d.Prereq.Length; i += 2)
                if (!planned.TryGetValue(d.Prereq[i], out var pre) || pre.Level < d.Prereq[i + 1])
                {
                    // Validate new ranks and dependents of refunded skills; tolerate unrelated legacy grants.
                    if (seen.Contains(pair.Key) || seen.Contains(d.Prereq[i])) { await Fail("prerequisite"); return; }
                }
        }
        long spentBefore = CharStore.GetDuelSpSpent(row);
        long spent = spentBefore + spDelta;
        long spLimit = DuelSkillRules.SpBudget;
        bool refundOnly = spentBefore > spLimit && !includesPurchase && changed.Count > 0 && spDelta <= 0;
        int availableTp = CharStore.AvailableDuelTp(row);
        if (spent < 0 || (spent > spLimit && !refundOnly) || tpDelta > availableTp)
        {
            await Fail($"points sp={spent}/{spLimit} tpDelta={tpDelta}/{availableTp}");
            return;
        }
        var updated = _store.SetDuelSkillsAndSpSpent(s.Account, row, planned, spent);
        if (updated == null) { await Fail("persist"); return; }
        s.Selected = updated;
        int index = s.Roster.FindIndex(c => c.Id == row.Id);
        if (index >= 0) s.Roster[index] = updated;
        if (autoAllocation) s.PracticeAuto = updated.Id;
        int sp = AvailableSp(s, updated.Level), tp = AvailableTp(s);
        await SendAsync(stream, s, 1, 29, Packets.BuySkillAck(tree, sp, tp, changed, mode), "skill29-ack");
        await SendAsync(stream, s, 0, 19, Packets.SkillInfoTown(sp, SkillList(s), tp), "skill29-sync");
    }

    private async Task HandleSkillResetAsync(Stream stream,GameSession s,byte[] body) {
        if (IsDuelChannel(s)) { await HandleDuelSkillResetAsync(stream, s, body); return; }
        bool valid=s.Selected!=null&&s.Account==s.Selected.AccountId&&s.Phase=="Town"&&body.Length==2&&body[0]<=1&&body[1]<=1;
        var updated=valid?_store.ResetLearnedSkills(s.Selected,DuelChannel(s)):null;
        if(updated!=null)ApplyTicketRow(s,updated);
        // 自动加点: C483 action=1 重置后客户端紧跟 C29 批量加点, 先登记待提交任务。
        s.PendingAutoAddQuest=0;
        if(updated!=null&&body[1]==1)
        {
            uint quest=CharStore.GetAcceptedQuests(updated)
                .FirstOrDefault(q=>SoulTournament.Chain(q)>0&&SoulTournament.EligibleLesson(updated,q));
            if(quest!=0){s.PendingAutoAddQuest=quest;s.PendingAutoAddUntil=Environment.TickCount64+30000;}
        }
        if(s.Selected!=null)await SendAsync(stream,s,0,19,Packets.SkillInfoTown(AvailableSp(s,s.Selected.Level),SkillList(s),CharStore.AvailableTp(s.Selected)),"skill483-snapshot19");

        await SendAsync(stream,s,1,483,updated!=null?new byte[]{1,body[0],body[1]}:Packets.BuySkillFail(19),"skill483-reset");
        _log.Write($"DIAG skill483 reset id={s.Selected?.Id} accepted={updated!=null} request={Convert.ToHexString(body)} sp={(s.Selected==null?0:CharStore.AvailableSp(s.Selected))}");
    }
    private async Task HandleSkillTrainingAsync(Stream stream,GameSession s,byte[] body) {
        if (IsDuelChannel(s)) { await HandleDuelSkillTrainingAsync(stream, s, body); return; }
        async Task Fail(string why)
        {
            _log.Write("DIAG skill29 rejected "+why);
            await SendAsync(stream,s,1,29,Packets.BuySkillFail(217),"skill29-fail");
            if (s.Selected != null && s.Authed && s.Selected.AccountId == s.Account)
                await SendLevelUpSkillsAsync(stream,s);
        }
        if(!s.Authed||s.Selected==null||s.Account!=s.Selected.AccountId||s.Phase!="Town"||body.Length<7){await Fail("context/body");return;}
        var row=s.Selected;int tree=body[0],count=body[1];bool duel=DuelChannel(s);
        if((tree!=0&&tree!=1&&tree!=255)||count<1||(body.Length!=3+4*count&&body.Length!=7+4*count)){await Fail("tree/length");return;}
        int mode=body[2+4*count];if(mode!=0&&mode!=1&&mode!=3){await Fail("mode");return;}
        var skills=CharStore.GetSkillsFor(row,duel);var planned=new Dictionary<int,(int Level,int Slot)>(skills);
        var changed=new List<(int Slot,int Skill,int Level)>();var used=skills.Values.Select(v=>v.Slot).ToHashSet();
        long spDelta=0;int tpDelta=0;var seen=new HashSet<int>();
        byte grow=CharStore.GetGrowType(row);
        bool discount=AwakeningSp.Enabled(row);
        var autoRanks=discount?AwakeningSp.AutoRanks(row.Job,grow,row.Level)
            :new Dictionary<int,int>();
        var floors=SkillBranches.Initial(grow,row.Level,row.Job).ToDictionary(v=>v[0],v=>v[1]);
        long expires=_store.PremiumExpirations(row.AccountId).GetValueOrDefault((byte)27);
        bool contract=expires>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int effectiveLevel=row.Level+(contract?5:0);
        int awakening=FixedSkillLevels.Awakening(row.Job,grow);
        for(int i=0;i<count;i++) {
            int at=2+4*i,id=body[at]|body[at+1]<<8,refund=body[at+2],n=body[at+3];
            var def=SkillBranches.Get(row.Job,id,grow);
            if(id==FixedSkillLevels.BasicAttack || id==awakening || ExpertJobs.IsSkill(id) ||
                !seen.Add(id)||refund>1||n==0||def==null){await Fail("skill/direction");return;}
            skills.TryGetValue(id,out var old);int target=old.Level+(refund==1?-n:n);
            int floor=Math.Max(floors.TryGetValue(id,out var minimum)?minimum:0,
                autoRanks.GetValueOrDefault(id));
            if(target<floor||target<0||(refund==0&&target>SkillCatalog.Cap(def,effectiveLevel))){await Fail("rank bounds");return;}
            long cost=0;for(int r=Math.Min(target,old.Level)+1;r<=Math.Max(target,old.Level);r++)cost+=AwakeningSp.Cost(discount,row.Job,id,def,r);
            if(refund==1)cost=-cost;
            if(def.UsesTp)tpDelta+=checked((int)cost);else spDelta+=cost;
            int slot;
            try { slot=skills.ContainsKey(id)?old.Slot:SkillCatalog.AllocateSlot(used,def.Active); }
            catch(InvalidDataException){await Fail("skill slots full");return;}
            if(target==0){planned.Remove(id);used.Remove(slot);}
            else {planned[id]=(target,slot);used.Add(slot);}
            changed.Add((slot,id,target));
        }
        foreach(var pair in planned) {
            var d=SkillBranches.Get(row.Job,pair.Key,grow);if(d==null)continue;
            for(int i=0;i+1<d.Prereq.Length;i+=2)if(!planned.TryGetValue(d.Prereq[i],out var pre) ||
                FixedSkillLevels.Rank(d.Prereq[i],pre.Level,awakening,row.Level,contract)<d.Prereq[i+1]) {
                // Validate new ranks and dependents of refunded skills; tolerate unrelated legacy grants.
                if(seen.Contains(pair.Key)||seen.Contains(d.Prereq[i])){await Fail("prerequisite");return;}
            }
        }
        long spent=CharStore.GetSpSpent(row,duel)+spDelta;
        if(spent<0||spent>CharStore.PanelSp(row,row.Level)||tpDelta>CharStore.AvailableTp(row,duel)){await Fail("points");return;}
        var updated=_store.CommitSkillPlan(row,planned,spent,duel);if(updated==null){await Fail("persist");return;}
        s.Selected=updated;int index=s.Roster.FindIndex(c=>c.Id==row.Id);if(index>=0)s.Roster[index]=updated;
        int sp=(int)CharStore.AvailableSp(updated,duel),tp=CharStore.AvailableTp(updated,duel);
        await SendAsync(stream,s,1,29,Packets.BuySkillAck(tree,sp,tp,changed,mode),"skill29-ack");
        await SendAsync(stream,s,0,19,Packets.SkillInfoTown(sp,SkillList(s),tp),"skill29-sync");
        if(s.PendingAutoAddQuest!=0&&Environment.TickCount64<=s.PendingAutoAddUntil)
        {
            uint quest=s.PendingAutoAddQuest;s.PendingAutoAddQuest=0;
            var marked=_store.StoreAutoAllocation(s.Selected,quest);
            if(marked!=null)
            {
                ApplyTicketRow(s,marked);
                await SendAsync(stream,s,0,561,Packets.ActiveQuestList(
                    QuestCatalog.EffectiveAccepted(marked,s.AcceptedQuests),marked),"autoadd-quest561");
                _log.Write($"DIAG duel-autoadd char={marked.Id} quest={quest} remaining={CharStore.QuestRemaining(marked,quest)}");
            }
        }
    }

    // 1.2 C778 技能窗口确认：仅确认本会话已提交的技能方案。
    private async Task ConfirmSkillWindowAsync(Stream stream,GameSession s,byte[] body)
    {
        var pending=s.PendingSkillWindow;
        s.PendingSkillWindow=null;
        bool accepted=pending is {} plan && CurrentPlayer(s) && s.Selected is {} row &&
            row.Id==plan.Character && CharStore.GetGrowType(row)==plan.Grow &&
            CharStore.StyleIndex(row)==plan.Style && s.Phase==plan.Phase &&
            (s.Phase=="Town" || s.Phase=="Dungeon" && s.SettlementPublished && !s.PlayerDead) &&
            body.Length==28 && BitConverter.ToInt32(body.AsSpan(13))==row.Job &&
            BitConverter.ToInt32(body.AsSpan(17))==(plan.Grow&15) &&
            body[21]==0 && BitConverter.ToInt32(body.AsSpan(22))==0 &&
            body[26]==plan.Mode && body[27]==0;
        await SendAsync(stream,s,1,778,accepted?Packets.AckU32(0):Packets.Fail(19),
            accepted?"skill-window-confirmed778":"skill-window-rejected778");
    }

    // C778 快捷栏排序/自动加点后同步回调(110cn LocalSkillQuickSlotSortPackets):
    // 28 字节结构, 成功回 [1,0,0,0,0], 此前无 handler 落 unknown。
    private async Task HandleQuickSlotSortAsync(Stream stream,GameSession s,byte[] body) {
        bool valid=s.Selected!=null&&s.Account==s.Selected.AccountId&&body.Length==28&&body[21]<=1&&body[27]==0;
        if(valid)await SendAsync(stream,s,0,19,SkillPacketFor(s),"quickslot778-sync19");
        await SendAsync(stream,s,1,778,valid?new byte[]{1,0,0,0,0}:new byte[]{0,0,0},"quickslot778-ack");

    }
}

