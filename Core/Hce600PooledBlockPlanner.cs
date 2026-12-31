using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

public static class Hce600PooledBlockPlanner
{
    public const int ManifestSchemaVersion = 2;
    public sealed record Frame(string TaskName,string RelativePath,string FullPath,string BaseId,string CoordinateShiftId,double? E,double? N,double? H,double? Yaw,string CalibrationFingerprint="");
    public sealed record Options(int TargetBlockSize=475,double OverlapFraction=.25,double HeightLayerMeters=3,double SpatialCellMeters=60,double YawSectorDegrees=45,double BridgeRadiusMeters=35,double BridgeYawToleranceDegrees=65,double LevelOverlapRadiusMeters=2.5);
    public sealed record Block(string Key,string CoordinateContext,int HeightLayer,int YawSector,int CellE,int CellN,IReadOnlyList<string> Primary,IReadOnlyList<string> Context,bool IsBridge);
    public sealed record Plan(IReadOnlyList<Block> Blocks,IReadOnlyDictionary<string,string> PrimaryOwners,IReadOnlyList<string> Warnings);

    public static string FrameKey(Frame f)
    {
        if(string.IsNullOrWhiteSpace(f.TaskName)||string.IsNullOrWhiteSpace(f.RelativePath)) throw new InvalidDataException("TaskName и RelativePath обязательны.");
        var rel=f.RelativePath.Replace('\\','/');
        if (rel.StartsWith("/", StringComparison.Ordinal) ||
            Path.IsPathRooted(rel) ||
            (rel.Length >= 2 && char.IsLetter(rel[0]) && rel[1] == ':') ||
            rel.Split('/').Any(x => x is "" or "." or ".."))
            throw new InvalidDataException("Frame path escapes ImageTask or is not a normalized relative path.");
        return f.TaskName.Trim().Replace('\\','/')+"/"+rel;
    }

    public static Plan Build(IEnumerable<Frame> source,Options? options=null)
    {
        var o=options??new Options();
        double levelRadius = o.LevelOverlapRadiusMeters;
        if(o.TargetBlockSize<450||o.TargetBlockSize>500||o.OverlapFraction<.20||o.OverlapFraction>.30||
           o.HeightLayerMeters<=0||o.SpatialCellMeters<=0||o.YawSectorDegrees<=0||o.YawSectorDegrees>180||
           o.BridgeRadiusMeters<=0||o.BridgeYawToleranceDegrees<0||o.LevelOverlapRadiusMeters<=0)
            throw new ArgumentOutOfRangeException(nameof(options));
        var all=(source??throw new ArgumentNullException(nameof(source))).Select(f=>(F:f,K:FrameKey(f))).ToList();
        if(all.Count==0) throw new InvalidDataException("Pooled frame pool is empty.");
        if(all.Select(x=>x.K).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=all.Count)
            throw new InvalidDataException("Duplicate namespaced frame key.");
        if(all.Any(x=>!File.Exists(x.F.FullPath))) throw new FileNotFoundException("Pooled frame is missing.");

        var blocks=new List<Block>();
        var owners=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var warnings=new List<string>();
        var contexts=all.GroupBy(x=>(x.F.BaseId??"").Trim()+"|"+(x.F.CoordinateShiftId??"").Trim()+"|CAL:"+((x.F.CalibrationFingerprint??"").Trim()))
            .OrderBy(x=>x.Key,StringComparer.Ordinal);

        foreach(var cg in contexts)
        {
            var trajectory=cg.ToList(); // Intake order is the ImageTask frame sequence; do not sort by Yaw/E/N.
            int missing=trajectory.Count(x=>!Valid(x.F));
            if(missing>0)
                throw new InvalidDataException($"Context {cg.Key}: {missing} frames lack finite E/N/H; pooled planning aborted.");

            // Split a trajectory only when a new frame overlaps an earlier E/N position
            // and belongs to a different height level. Smooth yaw turns and stair-step descents
            // remain in the same sequential trajectory segment.
            var segments=new List<List<(Frame F,string K)>>();
            var segment=new List<(Frame F,string K)>();
            var spatial=new Dictionary<(int E,int N),List<Frame>>();
            void StartNewSegment()
            {
                if(segment.Count>0) segments.Add(segment);
                segment=new List<(Frame F,string K)>();
                spatial.Clear();
            }
            foreach(var item in trajectory)
            {
                Frame f=item.F;
                int ce=(int)Math.Floor(f.E!.Value/levelRadius);
                int cn=(int)Math.Floor(f.N!.Value/levelRadius);
                bool overlappingOtherLevel=false;
                for(int de=-1;de<=1&&!overlappingOtherLevel;de++)
                for(int dn=-1;dn<=1&&!overlappingOtherLevel;dn++)
                {
                    if(!spatial.TryGetValue((ce+de,cn+dn),out var candidates)) continue;
                    overlappingOtherLevel=candidates.Any(p=>
                        Math.Abs(p.H!.Value-f.H!.Value)>o.HeightLayerMeters &&
                        Dist(p,f)<=levelRadius);
                }
                if(overlappingOtherLevel) StartNewSegment();
                segment.Add(item);
                var cell=(ce,cn);
                if(!spatial.TryGetValue(cell,out var bucket)) spatial[cell]=bucket=new List<Frame>();
                bucket.Add(f);
            }
            if(segment.Count>0) segments.Add(segment);

            // A short height-transition segment is not a standalone reconstruction.
            // Fold it into an adjacent trajectory before windowing so that it becomes
            // primary input of a robust neighbouring block, rather than a tiny BRIDGE.
            for (int i = 0; i < segments.Count;)
            {
                if (segments[i].Count >= 80 || segments.Count == 1) { i++; continue; }
                int target = i > 0 ? i - 1 : i + 1;
                if (target < 0 || target >= segments.Count)
                {
                    warnings.Add($"Short transition segment ({segments[i].Count} frames) has no adjacent trajectory to absorb it.");
                    i++;
                    continue;
                }
                if (target < i)
                {
                    segments[target].AddRange(segments[i]);
                    segments.RemoveAt(i);
                    i = Math.Max(0, target);
                }
                else
                {
                    segments[target].InsertRange(0, segments[i]);
                    segments.RemoveAt(i);
                }
            }

            int overlap=(int)Math.Round(o.TargetBlockSize*o.OverlapFraction);
            int primaryStep=o.TargetBlockSize-overlap;
            for(int segmentIndex=0;segmentIndex<segments.Count;segmentIndex++)
            {
                var ordered=segments[segmentIndex];
                int cellE=(int)Math.Floor(ordered.Average(x=>x.F.E!.Value)/o.SpatialCellMeters);
                int cellN=(int)Math.Floor(ordered.Average(x=>x.F.N!.Value)/o.SpatialCellMeters);
                int segmentBlockStart=blocks.Count;
                for(int windowStart=0,blockIndex=0;windowStart<ordered.Count;windowStart+=primaryStep,blockIndex++)
                {
                    int windowCount=Math.Min(o.TargetBlockSize,ordered.Count-windowStart);
                    int contextCount=blockIndex==0?0:Math.Min(overlap,windowCount);
                    int primaryStart=windowStart+contextCount;
                    int primaryCount=windowCount-contextCount;
                    var primary=ordered.Skip(primaryStart).Take(primaryCount).ToList();
                    var context=blockIndex==0?Array.Empty<string>()
                        : ordered.Skip(windowStart).Take(contextCount).Select(x=>x.K).ToArray();
                    string key=$"POOL/{Hash(cg.Key)}/S{segmentIndex:D4}/block_{blockIndex+1:D4}";
                    if(primary.Count+context.Length>o.TargetBlockSize)
                        throw new InvalidDataException("Pooled block including context exceeds configured hard limit.");
                    blocks.Add(new Block(key,cg.Key,segmentIndex,-1,cellE,cellN,
                        primary.Select(x=>x.K).ToArray(),context,false));
                    foreach(var x in primary)
                        if(!owners.TryAdd(x.K,key)) throw new InvalidDataException("Frame has multiple primary owners: "+x.K);
                    if(windowStart+windowCount>=ordered.Count) break;
                }

                // A primary tail smaller than 80 frames is not a viable SfM block.
                // Fold it into the preceding block; the expanded input may reach 550
                // frames, while primary ownership remains exactly-once.
                while(blocks.Count>segmentBlockStart+1)
                {
                    Block tail=blocks[^1], previous=blocks[^2];
                    int mergedSize=previous.Primary.Count+previous.Context.Count+tail.Primary.Count;
                    if(tail.Primary.Count>=80||mergedSize>550) break;
                    var merged=previous with
                    {
                        Primary=previous.Primary.Concat(tail.Primary).ToArray(),
                        // The tail context is the overlap already owned by the previous
                        // block's primary set; carrying it into the merged block would
                        // duplicate those frames and falsely exceed the 550-frame cap.
                        Context=previous.Context
                    };
                    if(merged.Primary.Count+merged.Context.Count>550) break;
                    blocks[^2]=merged;
                    foreach(string key in tail.Primary) owners[key]=previous.Key;
                    blocks.RemoveAt(blocks.Count-1);
                }
            }
        }

        // Bridges are context-only. Small bridge sets (<80 frames) are folded into
        // the adjacent ordinary blocks instead of launching a fragile 2–8 image SfM run.
        // Lower-pass frames become context for the upper block and vice versa. This
        // preserves cross-level tie context without assigning any frame a second primary owner.
        var normal=blocks.ToArray();
        foreach(var lower in normal)
        foreach(var upper in normal.Where(x=>x.CoordinateContext==lower.CoordinateContext&&
            x.HeightLayer==lower.HeightLayer+1&&!x.IsBridge))
        {
            var lf=all.Where(x=>lower.Primary.Contains(x.K,StringComparer.OrdinalIgnoreCase)).ToList();
            var uf=all.Where(x=>upper.Primary.Contains(x.K,StringComparer.OrdinalIgnoreCase)).ToList();
            var bridge=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var a in lf)
            {
                var nearest=uf.Select(b=>new { Item=b, Distance=Dist(a.F,b.F), Yaw=YawDiff(a.F.Yaw,b.F.Yaw) })
                    .Where(x=>x.Distance<=o.BridgeRadiusMeters&&x.Yaw<=o.BridgeYawToleranceDegrees)
                    .OrderBy(x=>x.Distance).FirstOrDefault();
                if(nearest is not null){bridge.Add(a.K);bridge.Add(nearest.Item.K);}
            }
            if(bridge.Count==0) continue;
            if(bridge.Count<80)
            {
                int lowerIndex=blocks.FindIndex(x=>x.Key==lower.Key);
                int upperIndex=blocks.FindIndex(x=>x.Key==upper.Key);
                Block currentLower=blocks[lowerIndex], currentUpper=blocks[upperIndex];
                string[] lowerContext=bridge.Where(k=>currentLower.Primary.Contains(k,StringComparer.OrdinalIgnoreCase)).ToArray();
                string[] upperContext=bridge.Where(k=>currentUpper.Primary.Contains(k,StringComparer.OrdinalIgnoreCase)).ToArray();
                var expandedLower=currentLower with { Context=currentLower.Context.Concat(upperContext)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
                var expandedUpper=currentUpper with { Context=currentUpper.Context.Concat(lowerContext)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
                if(expandedLower.Primary.Count+expandedLower.Context.Count<=550 &&
                   expandedUpper.Primary.Count+expandedUpper.Context.Count<=550)
                {
                    blocks[lowerIndex]=expandedLower;
                    blocks[upperIndex]=expandedUpper;
                    continue;
                }
                warnings.Add($"Small bridge {lower.Key} <-> {upper.Key} could not be folded within the 550-frame safety cap; bridge omitted from SfM execution.");
                continue;
            }
            blocks.Add(new Block($"POOL/{Hash(lower.CoordinateContext)}/BRIDGE/{Hash(lower.Key+"|"+upper.Key)}",
                lower.CoordinateContext,lower.HeightLayer,-1,lower.CellE,lower.CellN,
                Array.Empty<string>(),bridge.ToArray(),true));
        }
        if(owners.Count!=all.Count)
            throw new InvalidDataException($"Primary ownership incomplete: {all.Count-owners.Count} source frames have no owner.");
        return new Plan(blocks,owners,warnings);
    }
    public static bool ContributesSurfaceProducts(Block block) => block is not null && !block.IsBridge && block.Primary.Count > 0;
    private static bool Valid(Frame f)=>f.E.HasValue&&f.N.HasValue&&f.H.HasValue&&double.IsFinite(f.E.Value)&&double.IsFinite(f.N.Value)&&double.IsFinite(f.H.Value);
    private static int locatedTotal(List<(Frame F,string K)> a)=>a.Count(x=>Valid(x.F));
    private static double Norm(double a)=>(a%360+360)%360;
    private static double YawDiff(double? a,double? b){if(!a.HasValue||!b.HasValue||!double.IsFinite(a.Value)||!double.IsFinite(b.Value))return 0;double d=Math.Abs(Norm(a.Value)-Norm(b.Value));return Math.Min(d,360-d);}
    private static double Dist(Frame a,Frame b){double e=a.E!.Value-b.E!.Value,n=a.N!.Value-b.N!.Value;return Math.Sqrt(e*e+n*n);}
    private static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..10];
}

public static class Hce600PooledManifestStore
{
    public sealed record BlockState(string Status, string Fingerprint, string Error, DateTime UpdatedUtc);
    public sealed record Snapshot(
        int SchemaVersion,
        string Planner,
        DateTime CreatedUtc,
        IReadOnlyList<Hce600PooledBlockPlanner.Block> Blocks,
        IReadOnlyDictionary<string, string> PrimaryOwners,
        IReadOnlyDictionary<string, BlockState> States);

    private sealed record ManifestFile(
        int SchemaVersion,
        string Planner,
        DateTime CreatedUtc,
        IReadOnlyList<Hce600PooledBlockPlanner.Block> Blocks,
        IReadOnlyDictionary<string, string> PrimaryOwners,
        IReadOnlyDictionary<string, BlockState> States);

    public static string GetPath(string root)=>Path.Combine(root,"_PROCESS_QUEUE","pooled-queue-state.v2.json");

    public static void ValidateNewPlanAllowed(string legacyPath,string pooledPath)
    {
        if(File.Exists(legacyPath)) throw new InvalidOperationException("Legacy queue-state.json exists; pooled replanning is prohibited.");
        if(File.Exists(pooledPath)) throw new InvalidOperationException("Pooled manifest exists; use pooled resume.");
    }

    public static void SaveNew(string root,Hce600PooledBlockPlanner.Plan plan) =>
        SaveNew(root,plan,null);

    public static void SaveNew(string root,Hce600PooledBlockPlanner.Plan plan,
        IEnumerable<Hce600PooledBlockPlanner.Frame>? frames)
    {
        ArgumentNullException.ThrowIfNull(plan);
        string legacy=Hce600ResumeQueueStore.GetDefaultPath(root),path=GetPath(root);
        ValidateNewPlanAllowed(legacy,path);
        var frameMap=(frames??Array.Empty<Hce600PooledBlockPlanner.Frame>())
            .ToDictionary(Hce600PooledBlockPlanner.FrameKey,StringComparer.OrdinalIgnoreCase);
        var states=plan.Blocks.ToDictionary(x=>x.Key,
            x=>new BlockState("PENDING",
                frameMap.Count==0?ComputeBlockFingerprint(x):ComputeBlockFingerprint(x,frameMap),
                "",DateTime.UtcNow),StringComparer.Ordinal);
        var manifest=new ManifestFile(Hce600PooledBlockPlanner.ManifestSchemaVersion,
            "HCE600_POOLED_V2",DateTime.UtcNow,plan.Blocks,plan.PrimaryOwners,states);
        WriteAtomic(path,manifest);
    }


    /// <summary>
    /// Explicitly replaces only the pooled v2 planning manifest. The prior manifest is
    /// copied to a versioned SHA-256 verified history folder first; legacy queues and block
    /// workspaces are never opened for writing or deleted by this planning operation.
    /// </summary>
    public static string ReplanExplicitly(string root, Hce600PooledBlockPlanner.Plan plan,
        IEnumerable<Hce600PooledBlockPlanner.Frame>? frames = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        string fullRoot = Path.GetFullPath(root);
        string legacyPath = Hce600ResumeQueueStore.GetDefaultPath(fullRoot);
        if (File.Exists(legacyPath))
            throw new InvalidOperationException("Replan запрещён: обнаружен защищённый legacy queue-state.json.");
        string path = GetPath(fullRoot);
        if (!File.Exists(path))
            throw new FileNotFoundException("Replan требует существующий pooled v2 manifest.", path);

        string historyRoot = Path.Combine(fullRoot, "_PROCESS_QUEUE", "POOLED_PLAN_HISTORY");
        Directory.CreateDirectory(historyRoot);
        string version = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture)
            + "_" + Guid.NewGuid().ToString("N")[..8];
        string backup = Path.Combine(historyRoot, "pooled-queue-state.v2." + version + ".json");
        File.Copy(path, backup, overwrite: false);
        string hash;
        using (var stream = File.OpenRead(backup))
            hash = Convert.ToHexString(SHA256.HashData(stream));
        string hashPath = backup + ".sha256";
        File.WriteAllText(hashPath, hash + "  " + Path.GetFileName(backup) + Environment.NewLine,
            new UTF8Encoding(false));
        using (var verify = File.OpenRead(backup))
        {
            string actual = Convert.ToHexString(SHA256.HashData(verify));
            if (!string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Previous pooled plan backup SHA-256 verification failed.");
        }

        var frameMap = (frames ?? Array.Empty<Hce600PooledBlockPlanner.Frame>())
            .ToDictionary(Hce600PooledBlockPlanner.FrameKey, StringComparer.OrdinalIgnoreCase);
        var states = plan.Blocks.ToDictionary(x => x.Key,
            x => new BlockState("PENDING",
                frameMap.Count == 0 ? ComputeBlockFingerprint(x) : ComputeBlockFingerprint(x, frameMap),
                "Explicit replan " + version, DateTime.UtcNow), StringComparer.Ordinal);
        var manifest = new ManifestFile(Hce600PooledBlockPlanner.ManifestSchemaVersion,
            "HCE600_POOLED_V2", DateTime.UtcNow, plan.Blocks, plan.PrimaryOwners, states);
        WriteAtomic(path, manifest);
        return backup;
    }

    public static Snapshot Load(string root)
    {
        string path=GetPath(root);
        if(!File.Exists(path)) throw new FileNotFoundException("Pooled queue manifest not found.",path);
        ManifestFile? manifest=JsonSerializer.Deserialize<ManifestFile>(File.ReadAllText(path));
        if(manifest is null || manifest.SchemaVersion!=Hce600PooledBlockPlanner.ManifestSchemaVersion ||
            !string.Equals(manifest.Planner,"HCE600_POOLED_V2",StringComparison.Ordinal))
            throw new InvalidDataException("Unsupported or corrupt pooled queue manifest.");
        var blockKeys=manifest.Blocks.Select(x=>x.Key).ToHashSet(StringComparer.Ordinal);
        if(blockKeys.Count!=manifest.Blocks.Count ||
            manifest.States.Count!=manifest.Blocks.Count ||
            manifest.States.Keys.Any(x=>!blockKeys.Contains(x)))
            throw new InvalidDataException("Pooled manifest block/state keys are incomplete or duplicated.");
        foreach(var owner in manifest.PrimaryOwners)
        {
            if(!blockKeys.Contains(owner.Value) ||
                !manifest.Blocks.Any(b=>string.Equals(b.Key,owner.Value,StringComparison.Ordinal) &&
                    b.Primary.Contains(owner.Key,StringComparer.OrdinalIgnoreCase)))
                throw new InvalidDataException("Pooled primary-owner index does not match block membership: "+owner.Key);
        }
        var actualPrimary=manifest.Blocks.SelectMany(b=>b.Primary).ToList();
        if(actualPrimary.Count!=manifest.PrimaryOwners.Count ||
            actualPrimary.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=actualPrimary.Count)
            throw new InvalidDataException("Pooled manifest primary ownership is not exactly-once.");
        return new Snapshot(manifest.SchemaVersion,manifest.Planner,manifest.CreatedUtc,
            manifest.Blocks,manifest.PrimaryOwners,manifest.States);
    }

    public static Snapshot UpdateBlockState(string root,string blockKey,string status,string error="")
    {
        if(string.IsNullOrWhiteSpace(blockKey)||string.IsNullOrWhiteSpace(status))
            throw new ArgumentException("Pooled block key and status are required.");
        Snapshot snapshot=Load(root);
        if(!snapshot.States.ContainsKey(blockKey))
            throw new KeyNotFoundException("Pooled block key is not present in the manifest: "+blockKey);
        var states=snapshot.States.ToDictionary(x=>x.Key,x=>x.Value,StringComparer.Ordinal);
        states[blockKey]=new BlockState(status,snapshot.States[blockKey].Fingerprint,error??string.Empty,DateTime.UtcNow);
        var manifest=new ManifestFile(snapshot.SchemaVersion,snapshot.Planner,snapshot.CreatedUtc,
            snapshot.Blocks,snapshot.PrimaryOwners,states);
        WriteAtomic(GetPath(root),manifest);
        return Load(root);
    }

    public static string ComputeBlockFingerprint(Hce600PooledBlockPlanner.Block block)
    {
        string payload=string.Join("\n",new[]{block.Key,block.CoordinateContext,
            block.HeightLayer.ToString(CultureInfo.InvariantCulture),
            block.YawSector.ToString(CultureInfo.InvariantCulture),
            block.CellE.ToString(CultureInfo.InvariantCulture),
            block.CellN.ToString(CultureInfo.InvariantCulture),
            string.Join("|",block.Primary),string.Join("|",block.Context)});
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    public static string ComputeBlockFingerprint(Hce600PooledBlockPlanner.Block block,
        IReadOnlyDictionary<string,Hce600PooledBlockPlanner.Frame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var lines=new List<string>{ComputeBlockFingerprint(block)};
        foreach(string key in block.Primary.Concat(block.Context).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x=>x,StringComparer.OrdinalIgnoreCase))
        {
            if(!frames.TryGetValue(key,out var frame))
                throw new InvalidDataException("Pooled fingerprint frame is missing: "+key);
            var info=new FileInfo(frame.FullPath);
            if(!info.Exists) throw new FileNotFoundException("Pooled fingerprint source image is missing.",frame.FullPath);
            using var stream=File.OpenRead(frame.FullPath);
            string imageHash=Convert.ToHexString(SHA256.HashData(stream));
            lines.Add(string.Join("|",key,imageHash,info.Length.ToString(CultureInfo.InvariantCulture),
                frame.BaseId,frame.CoordinateShiftId,frame.CalibrationFingerprint,
                frame.E?.ToString("R",CultureInfo.InvariantCulture)??"",
                frame.N?.ToString("R",CultureInfo.InvariantCulture)??"",
                frame.H?.ToString("R",CultureInfo.InvariantCulture)??"",
                frame.Yaw?.ToString("R",CultureInfo.InvariantCulture)??""));
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",lines))));
    }

    private static void WriteAtomic(string path,ManifestFile manifest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string tmp=path+".tmp";
        File.WriteAllText(tmp,JsonSerializer.Serialize(manifest,new JsonSerializerOptions{WriteIndented=true}),new UTF8Encoding(false));
        File.Move(tmp,path,overwrite:true);
    }
}
