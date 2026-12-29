using System.Text.Json;

internal sealed partial class ModManager
{
    internal object PanelNames(JsonElement source,bool battle=false)
    {
        var ids=new HashSet<int>();
        void Visit(JsonElement node)
        {
            if(node.ValueKind==JsonValueKind.Array){foreach(var e in node.EnumerateArray())Visit(e);}
            if(node.ValueKind!=JsonValueKind.Object)return;
            foreach(var pair in node.EnumerateObject())
            {
                if((pair.Name is "itemId" or "item" or "material" or "partner" || battle && pair.Name is ("card" or "skin")) && pair.Value.ValueKind==JsonValueKind.Number&&pair.Value.TryGetInt32(out int n)&&n>0)
                    ids.Add(n);
                else Visit(pair.Value);
            }
        }
        Visit(source);
        if(ids.Count==0)return new{};
        var (file,digest)=LockPvf();
        using var lease=file;
        var rows=IndexFor(digest).Items.Where(x=>ids.Contains(x.id)).DistinctBy(x=>x.id).ToArray();
        var icons=ModSpriteMerge.PreviewIcons(Path.Combine(client,"ImagePacks2"),rows.Take(64).Select(x=>(x.icon,x.frame)),log);
        return rows.ToDictionary(x=>x.id,x=>new{x.name,icon=icons.GetValueOrDefault((x.icon,x.frame))});
    }

    // 手填编号、执行已保存的批次都要确认实装目录仍有实物，避免失效编号直接进入背包。
    internal IDisposable HoldGmNumber(int id)
    {
        if(id<=0||IsJewelAttribute(id))throw new InvalidDataException("该编号不能作为实物发放。");
        var (file,digest)=LockPvf();
        try
        {
            if(!IndexFor(digest).Items.Any(item=>item.id==id))
                throw new InvalidDataException($"实装物品目录中没有 #{id}，请核对物品编号和已启用的作品。");
            return file;
        }
        catch {file.Dispose();throw;}
    }

    // 多件入包和装扮管理共用当前已提交的物品目录，一次校验整单。
    internal IDisposable HoldPanelItems(JsonElement items)
    {
        if(items.GetArrayLength() is < 1 or > 9)throw new InvalidDataException("请选 1 至 9 件物品。");
        var (file,digest)=LockPvf();
        try
        {
            foreach(var item in items.EnumerateArray())
                if(!item.TryGetProperty("hash",out var hash)||hash.ValueKind!=JsonValueKind.String||hash.GetString()!=digest)
                    throw new InvalidDataException("物品目录已变化，请清空清单并重新选择物品。");
            var index=IndexFor(digest);
            int remaining=9;
            foreach(var p in items.EnumerateArray())
            {
                var id=p.GetProperty("itemId").GetInt32();
                var count=p.GetProperty("count").GetInt32();
                var name=p.GetProperty("name").GetString();
                var path=p.GetProperty("path").GetString();
                if(id<=0 || count<1||count>1000000 || IsJewelAttribute(id))throw new InvalidDataException("物品或数量无效。");
                var match=index.Items.FirstOrDefault(x=>x.id==id&&x.name==name&&x.path==path);
                if(match==null)throw new InvalidDataException($"当前客户端没有匹配的 {name} #{id}，请启用对应作品再试。");
                if(p.TryGetProperty("kind",out var kind)&&(kind.ValueKind!=JsonValueKind.String||kind.GetString()!=match.kind))
                    throw new InvalidDataException("物品类别已变化，请重新选择。");
                if(match.kind!="道具" && count!=1 && !(match.kind=="装备"&&count<=9))throw new InvalidDataException("装备每项最多 9 件，宠物和皮肤每项限一件。");
                int units=match.kind=="装备"?count:1;
                if(units>remaining)throw new InvalidDataException("每批最多 9 项，装备逐件计数。");
                remaining-=units;
            }
            return file;
        }
        catch{file.Dispose();throw;}
    }
}

