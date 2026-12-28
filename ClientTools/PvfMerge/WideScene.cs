#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using PvfCode.Services.PvfNkpi;

namespace PvfCode;

public static partial class ModArchiveAdapter
{
    // Keep edge art available for both modes. Switching the view never rewrites a live archive.
    private const string WideSky = "map/cataclysm/town/hendonmyre/wide_sky.ani";
    private sealed record WidePlan(int Width, List<string> Steps);

    // M = map and measured width. B = repeating backdrop. S = the packaged sky.
    // E = mirrored outside edge. Coordinates are in the original 600-high world.
    // F = a clipped fixed background. Optional frame:delay pairs preserve the
    // original loop. Only the measured outer edge is extended on its own layer.
    // Work on the composed map, never recompile its dialogue or gameplay tokens.
    private static void AddWideBackgrounds(NewNkpiArchive archive, List<NewNkpiBuildFile> files,
        Dictionary<string,List<Edit>> edits, Dictionary<string,string> expected, List<string> report)
    {
        if (!edits.TryGetValue(WideSky,out var gate) ||
            !gate.Any(e=>e.Part.RepairKey=="wide-seria-v1")) return;

        using var data=typeof(ModArchiveAdapter).Assembly.GetManifestResourceStream("CN100.WideScene.tsv")
            ?? throw new InvalidDataException("缺少本版宽屏图层表。");
        using var input=new StreamReader(data, new UTF8Encoding(false,true));
        var plans=new Dictionary<string,WidePlan>(Ignore);
        WidePlan? plan=null;
        while(input.ReadLine() is string row)
        {
            if(row.StartsWith("M\t",StringComparison.Ordinal))
            {
                string[] a=row.Split('\t');
                plan=new WidePlan(int.Parse(a[2],CultureInfo.InvariantCulture),new());
                plans.Add(a[1],plan);
            }
            else (plan??throw new InvalidDataException("宽屏图层表无所属地图。")).Steps.Add(row);
        }
        var pool=archive.StringPool;
        var originalAni=new HashSet<string>(Ignore);
        foreach(var file in files)
            if(file.FullPath.EndsWith(".ani",StringComparison.OrdinalIgnoreCase)) originalAni.Add(file.FullPath);
        var made=new Dictionary<string,string>(Ignore);
        var recipes=new Dictionary<string,(string Name,byte[] Buffer)>(StringComparer.Ordinal);
        var insertions=new Dictionary<string,byte[]>(StringComparer.Ordinal);
        byte[] Encode(string text)
        {
            if (!insertions.TryGetValue(text,out var encoded))
                insertions.Add(text,encoded=NewNkpiScriptCodec.CompileToNewScript("#PVF_File\n"+text,pool));
            return encoded;
        }
        string Create(string dir,string row,string[] a)
        {
            if(a[0]=="S")
            {
                if(dir+"wide_sky.ani"!=WideSky)throw new InvalidDataException("宽屏天空所在目录有变。");
                return "wide_sky.ani";
            }
            if(a[0]=="F" && a[1]=="map/town/03_middle_area/elven-hendon/middle.img")
            {
                const string house="animation/wide_hendon_middle.ani";
                if(dir!="map/cataclysm/town/elvengard/" || !edits.TryGetValue(dir+house,out var art) ||
                    !art.Any(e=>e.Part.RepairKey=="wide-seria-v1"))
                    throw new InvalidDataException("缺少艾尔文防线的侧景。");
                return house;
            }
            if(!recipes.TryGetValue(row,out var item))
            {
                bool flip=a[0] is "E" or "F";
                string name="w12_"+Digest(Encoding.UTF8.GetBytes(row))[..16].ToLowerInvariant()+".ani";
                string xy=flip?"0 0":a[3]+" "+a[4];
                string rate=flip?"-1.0 1.0":"1.0 1.0";
                string[] cycle=a.Length==7 ? a[6].Split(',') : new[]{a[2]+":120"};
                var text=new StringBuilder($"[LOOP]\n1\n[SHADOW]\n0\n[FRAME MAX]\n{cycle.Length}\n[IMAGE PATH]\n`{a[1]}`\n[/IMAGE PATH]\n");
                for(int i=0;i<cycle.Length;i++)
                {
                    string[] step=cycle[i].Split(':');
                    if(step.Length!=2 || !int.TryParse(step[0],out int frame) || frame<0 ||
                       !int.TryParse(step[1],out int delay) || delay<1)
                        throw new InvalidDataException("宽屏背景帧有误 "+dir);
                    text.Append($"[FRAME{i:D3}]\n[IMAGE EX]\n0 {frame}\n[IMAGE POS]\n{xy}\n[IMAGE RATE]\n{rate}\n[DELAY]\n{delay}\n");
                }
                item=(name,Encode(text.ToString()));
                recipes.Add(row,item);
            }
            string path=dir+item.Name;
            if(!made.TryAdd(path,row))
            {
                if(made[path]!=row) throw new InvalidDataException("宽屏图层重名 "+path);
                return item.Name;
            }
            if(originalAni.Contains(path))throw new InvalidDataException("已有同名资源，未覆盖 "+path);
            files.Add(new NewNkpiBuildFile{FullPath=path,OriginalIndex=-1,DataType=1,RawData=item.Buffer,IsUpdated=true});
            expected.Add(path,Digest(item.Buffer));
            return item.Name;
        }

        int updated=0,custom=0,back=0,edge=0;
        var tags=new Dictionary<int,string>();
        var added=new List<(int Pos,byte[] Data)>(2);
        foreach(var entry in archive.Entries)
        {
            var file=files[entry.OriginalIndex];
            string path=file.FullPath;
            if(!path.EndsWith(".map",StringComparison.OrdinalIgnoreCase)||!plans.Remove(path,out var map))continue;
            // User-authored replacement scenes own their art and may use different room geometry.
            if(edits.TryGetValue(path,out var edit)&&edit.Any(e=>string.IsNullOrEmpty(e.Part.RepairKey)))
            {
                ++custom;
                continue;
            }
            byte[] raw=file.IsUpdated?file.RawData:archive.GetFileRawData(entry);
            int ts=-1,te=-1,bg=-1,be=-1,an=-1,ae=-1;
            if(file.DataType!=1||raw.Length%ScriptTokenSize!=0)throw new InvalidDataException("地图格式有变 "+path);
            for(int pos=0;pos<raw.Length;pos+=ScriptTokenSize)
            {
                if(raw[pos]!=3)continue;
                int id=BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(pos+1));
                if(!tags.TryGetValue(id,out var tag))tags.Add(id,tag=pool.Resolve(id));
                switch(tag)
                {
                    case "[tile]": ts=pos; break;
                    case "[/tile]": te=pos; break;
                    case "[background animation]":
                        if(bg>=0)throw new InvalidDataException("地图有多段背景 "+path);
                        bg=pos;break;
                    case "[/background animation]":be=pos;break;
                    case "[animation]":
                        if(an>=0)throw new InvalidDataException("地图有多段固定动画 "+path);
                        an=pos;break;
                    case "[/animation]":ae=pos;break;
                }
            }
            if(ts<0||te<=ts||(te-ts-ScriptTokenSize)/ScriptTokenSize*224!=map.Width||
               ((bg!=-1||be!=-1)&&(bg<0||be<=bg))||((an!=-1||ae!=-1)&&(an<0||ae<=an)))
                throw new InvalidDataException("宽屏底图结构有变 "+path);
            string dir=path[..(path.LastIndexOf('/')+1)];
            var backgrounds=new StringBuilder();
            var sides=new StringBuilder();
            foreach(string row in map.Steps)
            {
                var a=row.Split('\t');
                bool fixedArt=a[0]=="F";
                if((fixedArt ? a.Length is not (6 or 7) || a[5] is not ("middleback" or "closeback" or "distantback")
                             : a.Length!=5 || a[0] is not ("B" or "E" or "S")) ||
                   !a[1].EndsWith(".img",StringComparison.Ordinal))
                    throw new InvalidDataException("宽屏素材定义有误 "+path);
                string name=Create(dir,row,a);
                if(a[0]=="E" || fixedArt)
                {
                    int x=int.Parse(a[3],CultureInfo.InvariantCulture);
                    if(map.Width>=1067 || (fixedArt ? x>map.Width/2 && x<map.Width : x!=0&&x<=map.Width && !(x==-29 && path.EndsWith("/gate_sainthorn.map",StringComparison.Ordinal))))throw new InvalidDataException("边砖位置有误 "+path);
                    string layer=fixedArt ? a[5] : a[1]=="map/town/01_seria_room/backgruond.img"?"distantback":"bottom";
                    sides.Append($"`{name}`\n`[{layer}]`\n{x} {a[4]} 0\n");
                    ++edge;
                }
                else
                {
                    backgrounds.Append($"[ani info]\n[filename]\n`{name}`\n[layer]\n`[distantback]`\n"+
                        "[order]\n`[below]`\n[loop y axis]\n1\n[/ani info]\n");
                    ++back;
                }
            }
            // The original parser resets a group on every new block. Prepend once to the existing
            // rolling group. Append to fixed animations to keep their original indices intact.
            added.Clear();
            if(backgrounds.Length==0 && !path.EndsWith("/gate_sainthorn.map",StringComparison.Ordinal))
                throw new InvalidDataException("宽屏衬底缺失 "+path);
            if(backgrounds.Length>0)
                added.Add(bg<0?(te+ScriptTokenSize,Encode("[background animation]\n"+backgrounds+"[/background animation]\n")):
                (bg+ScriptTokenSize,Encode(backgrounds.ToString())));
            if(sides.Length>0)added.Add(an<0?(raw.Length,Encode("[animation]\n"+sides+"[/animation]\n")):
                (ae,Encode(sides.ToString())));
            added.Sort((a,b)=>a.Pos.CompareTo(b.Pos));
            using var output=new MemoryStream(raw.Length+added.Sum(p=>p.Data.Length));
            int start=0;
            foreach(var (pos,bytes) in added)
            {
                output.Write(raw,start,pos-start);
                output.Write(bytes);
                start=pos;
            }
            output.Write(raw,start,raw.Length-start);
            file.RawData=output.ToArray();
            file.IsUpdated=true;
            expected[path]=Digest(file.RawData);
            ++updated;
        }
        if(plans.Count!=0)throw new InvalidDataException("本版缺少宽屏目标地图 "+plans.Keys.First());
        report.Add($"真宽屏 · 补景 {updated} 图，平铺 {back} 层，边砖 {edge} 层，新增 {made.Count} 份动画。沿用作者自有画面 {custom} 图。");
    }
}
