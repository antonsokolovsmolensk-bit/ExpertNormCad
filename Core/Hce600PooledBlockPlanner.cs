using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

public static class Hce600PooledBlockPlanner
{
    public const int ManifestSchemaVersion = 2;
    public sealed record Frame(string TaskName,string RelativePath,string FullPath,string BaseId,string CoordinateShiftId,double? E,double? N,double? H,double? Yaw);
    public sealed record Options(int TargetBlockSize=475,double OverlapFraction=.25,double HeightLayerMeters=3,double SpatialCellMeters=60,double YawSectorDegrees=45,double BridgeRadiusMeters=35,double BridgeYawToleranceDegrees=65);
    public sealed record Block(string Key,string CoordinateContext,int HeightLayer,int YawSector,int CellE,int CellN,IReadOnlyList<string> Primary,IReadOnlyList<string> Context,bool IsBridge);
    public sealed record Plan(IReadOnlyList<Block> Blocks,IReadOnlyDictionary<string,string> PrimaryOwners,IReadOnlyList<string> Warnings);

    public static string FrameKey(Frame f)
    {
        if(string.IsNullOrWhiteSpace(f.TaskName)||string.IsNullOrWhiteSpace(f.RelativePath)) throw new InvalidDataException("TaskName и RelativePath обязательны.");
        var rel=f.RelativePath.Replace('\\','/').TrimStart('/');
        if(Path.IsPathRooted(rel)||rel.Split('/').Any(x=>x=="..")) throw new InvalidDataException("Frame path escapes ImageTask.");
        return f.TaskName.Trim().Replace('\\','/')+"/"+rel;
    }

    public static Plan Build(IEnumerable<Frame> source,Options? options=null)
    {
        var o=options??new Options();
        if(o.TargetBlockSize<450||o.TargetBlockSize>500||o.OverlapFraction<.20||o.OverlapFraction>.30||o.HeightLayerMeters<=0||o.SpatialCellMeters<=0||o.YawSectorDegrees<=0||o.YawSectorDegrees>180||o.BridgeRadiusMeters<=0||o.BridgeYawToleranceDegrees<0) throw new ArgumentOutOfRangeException(nameof(options));
        var all=(source??throw new ArgumentNullException(nameof(source))).Select(f=>(F:f,K:FrameKey(f))).ToList();
        if(all.Count==0) throw new InvalidDataException("Pooled frame pool is empty.");
        if(all.Select(x=>x.K).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=all.Count) throw new InvalidDataException("Duplicate namespaced frame key.");
        if(all.Any(x=>!File.Exists(x.F.FullPath))) throw new FileNotFoundException("Pooled frame is missing.");
        var blocks=new List<Block>(); var owners=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase); var warnings=new List<string>();
        var contexts=all.GroupBy(x=>(x.F.BaseId??"").Trim()+"|"+(x.F.CoordinateShiftId??"").Trim()).OrderBy(x=>x.Key,StringComparer.Ordinal);
        foreach(var cg in contexts)
        {
            var located=cg.Where(x=>Valid(x.F)).ToList();
            int missing=cg.Count()-located.Count;
            if(missing>0) throw new InvalidDataException($"Context {cg.Key}: {missing} frames lack finite E/N/H/Yaw; pooled planning aborted to avoid silently dropping source frames.");
            var partitions=located.GroupBy(x=>(L:(int)Math.Floor(x.F.H!.Value/o.HeightLayerMeters),Y:(int)Math.Floor(Norm(x.F.Yaw!.Value)/o.YawSectorDegrees),E:(int)Math.Floor(x.F.E!.Value/o.SpatialCellMeters),N:(int)Math.Floor(x.F.N!.Value/o.SpatialCellMeters)))
                .OrderBy(g=>g.Key.L).ThenBy(g=>g.Key.Y).ThenBy(g=>g.Key.E).ThenBy(g=>g.Key.N).ToList();
            foreach(var pg in partitions)
            {
                var ordered=pg.OrderBy(x=>x.F.E).ThenBy(x=>x.F.N).ThenBy(x=>x.K,StringComparer.Ordinal).ToList();
                int overlap=(int)Math.Round(o.TargetBlockSize*o.OverlapFraction);
                int step=o.TargetBlockSize-overlap;
                if(ordered.Count<=o.TargetBlockSize)
                {
                    string singleKey=$"POOL/{Hash(cg.Key)}/L{pg.Key.L}/Y{pg.Key.Y}/E{pg.Key.E}/N{pg.Key.N}/block_0001";
                    var only=ordered.Select(x=>x.K).ToArray();
                    blocks.Add(new Block(singleKey,cg.Key,pg.Key.L,pg.Key.Y,pg.Key.E,pg.Key.N,only,Array.Empty<string>(),false));
                    foreach(var x in ordered) if(!owners.TryAdd(x.K,singleKey)) throw new InvalidDataException("Frame has multiple primary owners: "+x.K);
                    continue;
                }
                for(int windowStart=0,blockIndex=0;windowStart<ordered.Count;windowStart+=step,blockIndex++)
                {
                    int windowCount=Math.Min(o.TargetBlockSize,ordered.Count-windowStart);
                    int primaryStart=blockIndex==0?windowStart:windowStart+Math.Min(overlap,windowCount);
                    int primaryEnd=blockIndex==0?Math.Min(windowStart+step,ordered.Count):windowStart+windowCount;
                    var context=blockIndex==0
                        ? ordered.Skip(primaryEnd).Take(Math.Max(0,windowStart+windowCount-primaryEnd)).Select(x=>x.K).ToArray()
                        : ordered.Skip(windowStart).Take(Math.Min(overlap,windowCount)).Select(x=>x.K).ToArray();
                    var primary=ordered.Skip(primaryStart).Take(Math.Max(0,primaryEnd-primaryStart)).ToList();
                    string key=$"POOL/{Hash(cg.Key)}/L{pg.Key.L}/Y{pg.Key.Y}/E{pg.Key.E}/N{pg.Key.N}/block_{blockIndex+1:D4}";
                    if(primary.Count+context.Length>o.TargetBlockSize)
                        throw new InvalidDataException("Pooled block including context exceeds configured hard limit.");
                    blocks.Add(new Block(key,cg.Key,pg.Key.L,pg.Key.Y,pg.Key.E,pg.Key.N,primary.Select(x=>x.K).ToArray(),context,false));
                    foreach(var x in primary) if(!owners.TryAdd(x.K,key)) throw new InvalidDataException("Frame has multiple primary owners: "+x.K);
                    if(windowStart+windowCount>=ordered.Count) break;
                }
            }
        }
        // Bridge blocks connect adjacent height layers; they carry context only and never reassign ownership.
        var normal=blocks.ToArray();
        foreach(var lower in normal)
        foreach(var upper in normal.Where(x=>x.CoordinateContext==lower.CoordinateContext&&x.HeightLayer==lower.HeightLayer+1&&x.CellE==lower.CellE&&x.CellN==lower.CellN))
        {
            var lf=all.Where(x=>lower.Primary.Contains(x.K,StringComparer.OrdinalIgnoreCase)).ToList();
            var uf=all.Where(x=>upper.Primary.Contains(x.K,StringComparer.OrdinalIgnoreCase)).ToList();
            var bridge=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var a in lf)
            {
                var nearest=uf.Select(b=>new { Item=b, Distance=Dist(a.F,b.F), Yaw=YawDiff(a.F.Yaw!.Value,b.F.Yaw!.Value) })
                    .Where(x=>x.Distance<=o.BridgeRadiusMeters&&x.Yaw<=o.BridgeYawToleranceDegrees).OrderBy(x=>x.Distance).FirstOrDefault();
                if(nearest is not null){bridge.Add(a.K);bridge.Add(nearest.Item.K);}
            }
            if(bridge.Count>0) blocks.Add(new Block($"POOL/{Hash(lower.CoordinateContext)}/BRIDGE/{Hash(lower.Key + "|" + upper.Key)}",lower.CoordinateContext,lower.HeightLayer,-1,lower.CellE,lower.CellN,Array.Empty<string>(),bridge.ToArray(),true));
        }
        if(owners.Count!=all.Count) throw new InvalidDataException($"Primary ownership incomplete: {all.Count-owners.Count} source frames have no owner.");
        return new Plan(blocks,owners,warnings);
    }
    private static bool Valid(Frame f)=>f.E.HasValue&&f.N.HasValue&&f.H.HasValue&&f.Yaw.HasValue&&double.IsFinite(f.E.Value)&&double.IsFinite(f.N.Value)&&double.IsFinite(f.H.Value)&&double.IsFinite(f.Yaw.Value);
    private static int locatedTotal(List<(Frame F,string K)> a)=>a.Count(x=>Valid(x.F));
    private static double Norm(double a)=>(a%360+360)%360;
    private static double YawDiff(double a,double b){double d=Math.Abs(Norm(a)-Norm(b));return Math.Min(d,360-d);}
    private static double Dist(Frame a,Frame b){double e=a.E!.Value-b.E!.Value,n=a.N!.Value-b.N!.Value;return Math.Sqrt(e*e+n*n);}
    private static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..10];
}

public static class Hce600PooledManifestStore
{
    private sealed record Manifest(int SchemaVersion,string Planner,DateTime CreatedUtc,IReadOnlyList<Hce600PooledBlockPlanner.Block> Blocks,IReadOnlyDictionary<string,string> PrimaryOwners);
    public static string GetPath(string root)=>Path.Combine(root,"_PROCESS_QUEUE","pooled-queue-state.v2.json");
    public static void ValidateNewPlanAllowed(string legacyPath,string pooledPath)
    {
        if(File.Exists(legacyPath)) throw new InvalidOperationException("Legacy queue-state.json exists; pooled replanning is prohibited.");
        if(File.Exists(pooledPath)) throw new InvalidOperationException("Pooled manifest exists; use pooled resume.");
    }
    public static void SaveNew(string root,Hce600PooledBlockPlanner.Plan plan)
    {
        string legacy=Hce600ResumeQueueStore.GetDefaultPath(root),path=GetPath(root);ValidateNewPlanAllowed(legacy,path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);string tmp=path+".tmp";
        File.WriteAllText(tmp,JsonSerializer.Serialize(new Manifest(Hce600PooledBlockPlanner.ManifestSchemaVersion,"HCE600_POOLED_V2",DateTime.UtcNow,plan.Blocks,plan.PrimaryOwners),new JsonSerializerOptions{WriteIndented=true}));
        File.Move(tmp,path);
    }
}
