using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

namespace ExpertNormCAD.Core;

public sealed record Hce600Sim3Control(string ImageName, double Easting, double Northing, double Height);
public sealed record Hce600Sim3Fit(double Scale, double[,] Rotation, double Tx, double Ty, double Tz,
    IReadOnlyList<string> InlierImageNames, double RmsPlanMeters, double RmsHeightMeters)
{
    public double[] ToColmapTransform()
    {
        Quaternion q = Hce600RansacSim3.MatrixToQuaternion(Rotation);
        return new[] { Scale, (double)q.W, q.X, q.Y, q.Z, Tx, Ty, Tz };
    }
}

/// <summary>Robust 3D Umeyama Sim(3) fit and COLMAP TXT model transform. No COLMAP model_aligner process.</summary>
public static class Hce600RansacSim3
{
    public const double InlierPlanThresholdMeters = 0.10;
    public const double InlierHeightThresholdMeters = 0.10;
    public const int MinimumInliers = 6;

    private sealed record Pair(string Name, D3 Source, D3 Target);
    private sealed record Fit(double Scale, double[,] Rotation, D3 Translation);

    public static Hce600Sim3Fit FitFromFiles(string imagesTxt, string referencesPath)
    {
        var centers = Hce600ColmapGeoreference.ReadRegisteredCameraCenters(imagesTxt)
            .ToDictionary(x => x.ImageName, StringComparer.OrdinalIgnoreCase);
        var pairs = new List<Pair>();
        foreach (string raw in File.ReadLines(referencesPath))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            string[] p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 4) continue;
            if (!double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double e) ||
                !double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ||
                !double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double h) ||
                !double.IsFinite(e) || !double.IsFinite(n) || !double.IsFinite(h)) continue;
            if (!centers.TryGetValue(p[0], out var camera)) continue;
            pairs.Add(new Pair(p[0], new D3(camera.X, camera.Y, camera.Z),
                new D3(e, n, h)));
        }
        if (pairs.Count < MinimumInliers)
            throw new InvalidDataException($"RANSAC Sim3: valid camera/RTK pairs={pairs.Count}; minimum={MinimumInliers}.");

        var best = new List<Pair>();
        Fit? bestFit = null;
        var random = new Random(0x6002026);
        int iterations = Math.Clamp(pairs.Count * 24, 1200, 5000);
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            int a = random.Next(pairs.Count), b = random.Next(pairs.Count), c = random.Next(pairs.Count);
            if (a == b || a == c || b == c) continue;
            var sample = new[] { pairs[a], pairs[b], pairs[c] };
            if (!TryFitUmeyama(sample, out var candidate)) continue;
            var inliers = pairs.Where(pair => IsInlier(candidate, pair)).ToList();
            if (inliers.Count > best.Count ||
                (inliers.Count == best.Count && inliers.Count >= MinimumInliers &&
                 TotalSquaredResidual(candidate, inliers) < TotalSquaredResidual(bestFit!, best)))
            {
                best = inliers;
                bestFit = candidate;
            }
        }
        if (best.Count < MinimumInliers || bestFit is null)
            throw new InvalidDataException($"RANSAC Sim3 found only {best.Count} inliers at plan/height <=10 cm; minimum={MinimumInliers}.");

        for (int iteration = 0; iteration < 4; iteration++)
        {
            if (!TryFitUmeyama(best, out var refined))
                throw new InvalidDataException("RANSAC Sim3: Umeyama SVD refinement is singular.");
            var next = pairs.Where(pair => IsInlier(refined, pair)).ToList();
            bestFit = refined;
            if (next.Count == best.Count) break;
            if (next.Count < MinimumInliers)
                throw new InvalidDataException("RANSAC Sim3 refinement reduced the inlier set below six cameras.");
            best = next;
        }
        if (!TryFitUmeyama(best, out bestFit))
            throw new InvalidDataException("RANSAC Sim3 final Umeyama fit failed.");
        var finalInliers = pairs.Where(pair => IsInlier(bestFit, pair)).ToList();
        if (finalInliers.Count < MinimumInliers)
            throw new InvalidDataException("RANSAC Sim3 final inlier set is below six cameras.");
        double rmsPlan = Math.Sqrt(finalInliers.Average(p => Math.Pow(PlanResidual(bestFit, p), 2)));
        double rmsHeight = Math.Sqrt(finalInliers.Average(p => Math.Pow(HeightResidual(bestFit, p), 2)));
        return new Hce600Sim3Fit(bestFit.Scale, bestFit.Rotation, bestFit.Translation.X,
            bestFit.Translation.Y, bestFit.Translation.Z,
            finalInliers.Select(x => x.Name).ToArray(), rmsPlan, rmsHeight);
    }

    public static void WriteTransform(string path, Hce600Sim3Fit fit)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, string.Join(" ", fit.ToColmapTransform().Select(x =>
            x.ToString("R", CultureInfo.InvariantCulture))) + Environment.NewLine, new UTF8Encoding(false));
    }

    public static void TransformColmapTextModel(string sourceTextDirectory, string outputTextDirectory,
        Hce600Sim3Fit fit)
    {
        string sourceImages = Path.Combine(sourceTextDirectory, "images.txt");
        string sourcePoints = Path.Combine(sourceTextDirectory, "points3D.txt");
        string sourceCameras = Path.Combine(sourceTextDirectory, "cameras.txt");
        if (!File.Exists(sourceImages) || !File.Exists(sourcePoints) || !File.Exists(sourceCameras))
            throw new FileNotFoundException("COLMAP TXT model must contain images.txt, points3D.txt and cameras.txt.");
        if (Directory.Exists(outputTextDirectory))
            Directory.Delete(outputTextDirectory, true);
        Directory.CreateDirectory(outputTextDirectory);
        File.Copy(sourceCameras, Path.Combine(outputTextDirectory, "cameras.txt"));
        TransformImages(sourceImages, Path.Combine(outputTextDirectory, "images.txt"), fit);
        TransformPoints(sourcePoints, Path.Combine(outputTextDirectory, "points3D.txt"), fit);
    }

    public static void WriteResidualReports(string imagesTxt, string referencesPath, string csvPath, string jsonPath,
        Hce600Sim3Fit fit)
    {
        var references = File.ReadLines(referencesPath).Where(x => !string.IsNullOrWhiteSpace(x) && !x.TrimStart().StartsWith("#"))
            .Select(x => x.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(x => x.Length >= 4)
            .ToDictionary(x => x[0], x => (E: double.Parse(x[1], CultureInfo.InvariantCulture),
                N: double.Parse(x[2], CultureInfo.InvariantCulture), H: double.Parse(x[3], CultureInfo.InvariantCulture)),
                StringComparer.OrdinalIgnoreCase);
        var inliers = new HashSet<string>(fit.InlierImageNames, StringComparer.OrdinalIgnoreCase);
        var rows = new List<object>();
        var csv = new StringBuilder("ImageName,Easting,Northing,Height,CameraX,CameraY,CameraZ,Residual_Plan_m,Residual_Height_m,Status,Sim3Inlier\r\n");
        foreach (var camera in Hce600ColmapGeoreference.ReadRegisteredCameraCenters(imagesTxt))
        {
            if (!references.TryGetValue(camera.ImageName, out var target)) continue;
            double dx = camera.X - target.E, dy = camera.Y - target.N, dh = camera.Z - target.H;
            double plan = Math.Sqrt(dx * dx + dy * dy), height = Math.Abs(dh);
            string status = Hce600PooledSparseModelQa.ClassifyResidual(plan, height);
            bool inlier = inliers.Contains(camera.ImageName);
            csv.Append(Csv(camera.ImageName)).Append(',')
                .Append(N(target.E)).Append(',').Append(N(target.N)).Append(',').Append(N(target.H)).Append(',')
                .Append(N(camera.X)).Append(',').Append(N(camera.Y)).Append(',').Append(N(camera.Z)).Append(',')
                .Append(N(plan)).Append(',').Append(N(height)).Append(',').Append(status).Append(',')
                .Append(inlier ? "1" : "0").Append("\r\n");
            rows.Add(new { camera.ImageName, target.E, target.N, target.H, camera.X, camera.Y, camera.Z,
                residualPlanMeters = plan, residualHeightMeters = height, status, sim3Inlier = inlier });
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(csvPath))!);
        File.WriteAllText(csvPath, csv.ToString(), new UTF8Encoding(true));
        File.WriteAllText(jsonPath, System.Text.Json.JsonSerializer.Serialize(new {
            schema = "HCE600_RANSAC_SIM3_RTK_RESIDUALS_V1",
            algorithm = "Deterministic RANSAC + Umeyama SVD Sim(3)",
            inlierPlanThresholdMeters = InlierPlanThresholdMeters,
            inlierHeightThresholdMeters = InlierHeightThresholdMeters,
            minimumInliers = MinimumInliers,
            fit = new { fit.Scale, fit.Tx, fit.Ty, fit.Tz, rmsPlanMeters = fit.RmsPlanMeters,
                rmsHeightMeters = fit.RmsHeightMeters, inlierCount = fit.InlierImageNames.Count },
            cameras = rows
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    private static bool IsInlier(Fit fit, Pair pair) =>
        PlanResidual(fit, pair) <= InlierPlanThresholdMeters &&
        HeightResidual(fit, pair) <= InlierHeightThresholdMeters;
    private static double PlanResidual(Fit fit, Pair pair)
    {
        D3 p = Apply(fit, pair.Source);
        return Math.Sqrt(Math.Pow(p.X - pair.Target.X, 2) + Math.Pow(p.Y - pair.Target.Y, 2));
    }
    private static double HeightResidual(Fit fit, Pair pair) =>
        Math.Abs(Apply(fit, pair.Source).Z - pair.Target.Z);
    private static double TotalSquaredResidual(Fit fit, IEnumerable<Pair> pairs) =>
        pairs.Sum(p => Math.Pow(PlanResidual(fit, p), 2) + Math.Pow(HeightResidual(fit, p), 2));
    private static D3 Apply(Fit fit, D3 p) => new(
        fit.Scale * (fit.Rotation[0,0]*p.X + fit.Rotation[0,1]*p.Y + fit.Rotation[0,2]*p.Z) + fit.Translation.X,
        fit.Scale * (fit.Rotation[1,0]*p.X + fit.Rotation[1,1]*p.Y + fit.Rotation[1,2]*p.Z) + fit.Translation.Y,
        fit.Scale * (fit.Rotation[2,0]*p.X + fit.Rotation[2,1]*p.Y + fit.Rotation[2,2]*p.Z) + fit.Translation.Z);

    private static bool TryFitUmeyama(IReadOnlyList<Pair> pairs, out Fit fit)
    {
        fit = null!;
        if (pairs.Count < 3) return false;
        D3 mx = Mean(pairs.Select(p => p.Source)), my = Mean(pairs.Select(p => p.Target));
        var covariance = new double[3,3];
        double variance = 0;
        foreach (var pair in pairs)
        {
            D3 x = pair.Source - mx, y = pair.Target - my;
            double[] xv = { x.X, x.Y, x.Z }, yv = { y.X, y.Y, y.Z };
            for (int r=0;r<3;r++) for(int c=0;c<3;c++) covariance[r,c] += yv[r]*xv[c];
            variance += x.LengthSquared();
        }
        if (variance < 1e-8) return false;
        var gram = new double[3,3];
        for(int r=0;r<3;r++) for(int c=0;c<3;c++)
            for(int k=0;k<3;k++) gram[r,c] += covariance[k,r]*covariance[k,c];
        Eigen(gram, out double[] values, out double[,] v);
        int[] order = Enumerable.Range(0,3).OrderByDescending(i=>values[i]).ToArray();
        var vv = new double[3,3]; var u = new double[3,3];
        for(int col=0;col<3;col++) for(int row=0;row<3;row++) vv[row,col]=v[row,order[col]];
        for(int col=0;col<2;col++)
        {
            double sigma=Math.Sqrt(Math.Max(0,values[order[col]]));
            if(sigma<1e-10) return false;
            for(int row=0;row<3;row++)
                for(int k=0;k<3;k++) u[row,col]+=covariance[row,k]*vv[k,col]/sigma;
            NormalizeColumn(u,col);
        }
        CrossColumns(u);
        // Complete the right singular basis with a right-handed third axis.
        CrossColumns(vv);
        var uvT=Multiply(u,Transpose(vv));
        double det=Determinant(uvT);
        var d=new double[,]{{1,0,0},{0,1,0},{0,0,det<0?-1:1}};
        var rotation=Multiply(Multiply(u,d),Transpose(vv));
        double sigma0=Math.Sqrt(Math.Max(0,values[order[0]]));
        double sigma1=Math.Sqrt(Math.Max(0,values[order[1]]));
        double sigma2=Math.Sqrt(Math.Max(0,values[order[2]]));
        double scale=(sigma0+sigma1+(det<0?-sigma2:sigma2))/variance;
        if(!double.IsFinite(scale)||scale<=0||Math.Abs(Determinant(rotation)-1)>1e-3) return false;
        D3 rotated=Rotate(rotation,mx);
        D3 translation=my-rotated*scale;
        fit=new Fit(scale,rotation,translation);
        return true;
    }

    private static void TransformImages(string input, string output, Hce600Sim3Fit fit)
    {
        DQuaternion qR=MatrixToQuaternionDouble(fit.Rotation);
        DQuaternion qInv=qR.Conjugate();
        var lines=File.ReadAllLines(input);
        using var writer=new StreamWriter(output,false,new UTF8Encoding(false));
        for(int i=0;i<lines.Length;i++)
        {
            string line=lines[i];
            if(line.Length==0||line.StartsWith("#",StringComparison.Ordinal)){writer.WriteLine(line);continue;}
            string[] p=line.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            if(p.Length<10){writer.WriteLine(line);continue;}
            double qw=double.Parse(p[1],CultureInfo.InvariantCulture), qx=double.Parse(p[2],CultureInfo.InvariantCulture),
                qy=double.Parse(p[3],CultureInfo.InvariantCulture), qz=double.Parse(p[4],CultureInfo.InvariantCulture);
            double tx=double.Parse(p[5],CultureInfo.InvariantCulture),ty=double.Parse(p[6],CultureInfo.InvariantCulture),tz=double.Parse(p[7],CultureInfo.InvariantCulture);
            DQuaternion q=new DQuaternion(qx,qy,qz,qw).Normalized();
            D3 center=-Rotate(q.Conjugate(),new D3(tx,ty,tz));
            D3 moved=Apply(new Fit(fit.Scale,fit.Rotation,new D3(fit.Tx,fit.Ty,fit.Tz)),
                center);
            DQuaternion qNew=(q*qInv).Normalized();
            D3 tNew=-Rotate(qNew,moved);
            p[1]=qNew.W.ToString("R",CultureInfo.InvariantCulture);p[2]=qNew.X.ToString("R",CultureInfo.InvariantCulture);
            p[3]=qNew.Y.ToString("R",CultureInfo.InvariantCulture);p[4]=qNew.Z.ToString("R",CultureInfo.InvariantCulture);
            p[5]=tNew.X.ToString("R",CultureInfo.InvariantCulture);p[6]=tNew.Y.ToString("R",CultureInfo.InvariantCulture);p[7]=tNew.Z.ToString("R",CultureInfo.InvariantCulture);
            writer.WriteLine(string.Join(" ",p));
            if(i+1<lines.Length) writer.WriteLine(lines[++i]); // points2D observation line
        }
    }

    private static void TransformPoints(string input,string output,Hce600Sim3Fit fit)
    {
        using var writer=new StreamWriter(output,false,new UTF8Encoding(false));
        foreach(string line in File.ReadLines(input))
        {
            if(line.Length==0||line.StartsWith("#",StringComparison.Ordinal)){writer.WriteLine(line);continue;}
            string[] p=line.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            if(p.Length<8){writer.WriteLine(line);continue;}
            D3 point=new(double.Parse(p[1],CultureInfo.InvariantCulture),double.Parse(p[2],CultureInfo.InvariantCulture),double.Parse(p[3],CultureInfo.InvariantCulture));
            D3 moved=Apply(new Fit(fit.Scale,fit.Rotation,new D3(fit.Tx,fit.Ty,fit.Tz)),point);
            p[1]=moved.X.ToString("R",CultureInfo.InvariantCulture);p[2]=moved.Y.ToString("R",CultureInfo.InvariantCulture);p[3]=moved.Z.ToString("R",CultureInfo.InvariantCulture);
            writer.WriteLine(string.Join(" ",p));
        }
    }

    private static D3 Rotate(DQuaternion q,D3 v)
    {
        double x=q.X,y=q.Y,z=q.Z,w=q.W;
        double xx=1-2*(y*y+z*z),xy=2*(x*y-z*w),xz=2*(x*z+y*w);
        double yx=2*(x*y+z*w),yy=1-2*(x*x+z*z),yz=2*(y*z-x*w);
        double zx=2*(x*z-y*w),zy=2*(y*z+x*w),zz=1-2*(x*x+y*y);
        return new D3(xx*v.X+xy*v.Y+xz*v.Z,yx*v.X+yy*v.Y+yz*v.Z,zx*v.X+zy*v.Y+zz*v.Z);
    }
    private readonly record struct DQuaternion(double X,double Y,double Z,double W)
    {
        public DQuaternion Conjugate()=>new(-X,-Y,-Z,W);
        public DQuaternion Normalized(){double n=Math.Sqrt(X*X+Y*Y+Z*Z+W*W);return n<1e-15?throw new InvalidDataException("COLMAP quaternion is degenerate."):new DQuaternion(X/n,Y/n,Z/n,W/n);}
        public static DQuaternion operator *(DQuaternion a,DQuaternion b)=>new(
            a.W*b.X+a.X*b.W+a.Y*b.Z-a.Z*b.Y,
            a.W*b.Y-a.X*b.Z+a.Y*b.W+a.Z*b.X,
            a.W*b.Z+a.X*b.Y-a.Y*b.X+a.Z*b.W,
            a.W*b.W-a.X*b.X-a.Y*b.Y-a.Z*b.Z);
    }
    private static DQuaternion MatrixToQuaternionDouble(double[,] m)
    {
        double trace=m[0,0]+m[1,1]+m[2,2],w,x,y,z;
        if(trace>0){double s=Math.Sqrt(trace+1)*2;w=.25*s;x=(m[2,1]-m[1,2])/s;y=(m[0,2]-m[2,0])/s;z=(m[1,0]-m[0,1])/s;}
        else if(m[0,0]>m[1,1]&&m[0,0]>m[2,2]){double s=Math.Sqrt(1+m[0,0]-m[1,1]-m[2,2])*2;w=(m[2,1]-m[1,2])/s;x=.25*s;y=(m[0,1]+m[1,0])/s;z=(m[0,2]+m[2,0])/s;}
        else if(m[1,1]>m[2,2]){double s=Math.Sqrt(1+m[1,1]-m[0,0]-m[2,2])*2;w=(m[0,2]-m[2,0])/s;x=(m[0,1]+m[1,0])/s;y=.25*s;z=(m[1,2]+m[2,1])/s;}
        else{double s=Math.Sqrt(1+m[2,2]-m[0,0]-m[1,1])*2;w=(m[1,0]-m[0,1])/s;x=(m[0,2]+m[2,0])/s;y=(m[1,2]+m[2,1])/s;z=.25*s;}
        return new DQuaternion(x,y,z,w).Normalized();
    }
    public static void TransformDensePly(string inputPath,string outputPath,Hce600Sim3Fit fit)
    {
        var internalFit=new Fit(fit.Scale,fit.Rotation,new D3(fit.Tx,fit.Ty,fit.Tz));
        Hce600ColmapGeoreference.TransformPlyCoordinates(inputPath,outputPath,
            point=>{D3 moved=Apply(internalFit,new D3(point.X,point.Y,point.Z));return (moved.X,moved.Y,moved.Z);},
            normal=>{D3 moved=Rotate(fit.Rotation,new D3(normal.X,normal.Y,normal.Z));double length=Math.Sqrt(moved.LengthSquared);return length>1e-12?(moved.X/length,moved.Y/length,moved.Z/length):(0d,0d,0d);});
    }

    {
        double x=q.X,y=q.Y,z=q.Z,w=q.W;
        double xx=1-2*(y*y+z*z),xy=2*(x*y-z*w),xz=2*(x*z+y*w);
        double yx=2*(x*y+z*w),yy=1-2*(x*x+z*z),yz=2*(y*z-x*w);
        double zx=2*(x*z-y*w),zy=2*(y*z+x*w),zz=1-2*(x*x+y*y);
        return new D3(xx*v.X+xy*v.Y+xz*v.Z,yx*v.X+yy*v.Y+yz*v.Z,zx*v.X+zy*v.Y+zz*v.Z);
    }
    private readonly record struct D3(double X,double Y,double Z)
    {
        public double LengthSquared=>X*X+Y*Y+Z*Z;
        public static D3 operator +(D3 a,D3 b)=>new(a.X+b.X,a.Y+b.Y,a.Z+b.Z);
        public static D3 operator -(D3 a,D3 b)=>new(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
        public static D3 operator -(D3 a)=>new(-a.X,-a.Y,-a.Z);
        public static D3 operator *(D3 a,double s)=>new(a.X*s,a.Y*s,a.Z*s);
    }
    private static D3 Mean(IEnumerable<D3> v){var a=v.ToArray();return new D3(a.Average(x=>x.X),a.Average(x=>x.Y),a.Average(x=>x.Z));}
    private static D3 Rotate(double[,] r,D3 p)=>new(r[0,0]*p.X+r[0,1]*p.Y+r[0,2]*p.Z,r[1,0]*p.X+r[1,1]*p.Y+r[1,2]*p.Z,r[2,0]*p.X+r[2,1]*p.Y+r[2,2]*p.Z);
    private static void Eigen(double[,] source,out double[] values,out double[,] vectors)
    {
        var a=(double[,])source.Clone();vectors=new double[,]{{1,0,0},{0,1,0},{0,0,1}};
        for(int it=0;it<80;it++){int p=0,q=1;double max=Math.Abs(a[0,1]);if(Math.Abs(a[0,2])>max){p=0;q=2;max=Math.Abs(a[0,2]);}if(Math.Abs(a[1,2])>max){p=1;q=2;max=Math.Abs(a[1,2]);}if(max<1e-12)break;
            double angle=.5*Math.Atan2(2*a[p,q],a[q,q]-a[p,p]),c=Math.Cos(angle),s=Math.Sin(angle);
            double app=c*c*a[p,p]-2*s*c*a[p,q]+s*s*a[q,q],aqq=s*s*a[p,p]+2*s*c*a[p,q]+c*c*a[q,q];
            for(int k=0;k<3;k++){if(k==p||k==q)continue;double kp=a[k,p],kq=a[k,q];a[k,p]=a[p,k]=c*kp-s*kq;a[k,q]=a[q,k]=s*kp+c*kq;}
            a[p,p]=app;a[q,q]=aqq;a[p,q]=a[q,p]=0;for(int k=0;k<3;k++){double vp=vectors[k,p],vq=vectors[k,q];vectors[k,p]=c*vp-s*vq;vectors[k,q]=s*vp+c*vq;}}
        values=new[]{a[0,0],a[1,1],a[2,2]};
    }
    private static void NormalizeColumn(double[,] m,int c){double n=Math.Sqrt(m[0,c]*m[0,c]+m[1,c]*m[1,c]+m[2,c]*m[2,c]);for(int r=0;r<3;r++)m[r,c]/=n;}
    private static void CrossColumns(double[,] m){double x=m[1,0]*m[2,1]-m[2,0]*m[1,1],y=m[2,0]*m[0,1]-m[0,0]*m[2,1],z=m[0,0]*m[1,1]-m[1,0]*m[0,1];double n=Math.Sqrt(x*x+y*y+z*z);if(n<1e-12)throw new InvalidDataException("Umeyama SVD basis is degenerate.");m[0,2]=x/n;m[1,2]=y/n;m[2,2]=z/n;}
    private static double[,] Transpose(double[,] a){var b=new double[3,3];for(int i=0;i<3;i++)for(int j=0;j<3;j++)b[i,j]=a[j,i];return b;}
    private static double[,] Multiply(double[,] a,double[,] b){var c=new double[3,3];for(int i=0;i<3;i++)for(int j=0;j<3;j++)for(int k=0;k<3;k++)c[i,j]+=a[i,k]*b[k,j];return c;}
    private static double Determinant(double[,] a)=>a[0,0]*(a[1,1]*a[2,2]-a[1,2]*a[2,1])-a[0,1]*(a[1,0]*a[2,2]-a[1,2]*a[2,0])+a[0,2]*(a[1,0]*a[2,1]-a[1,1]*a[2,0]);
    internal static Quaternion MatrixToQuaternion(double[,] m)
    {
        double trace=m[0,0]+m[1,1]+m[2,2],w,x,y,z;
        if(trace>0){double s=Math.Sqrt(trace+1)*2;w=.25*s;x=(m[2,1]-m[1,2])/s;y=(m[0,2]-m[2,0])/s;z=(m[1,0]-m[0,1])/s;}
        else if(m[0,0]>m[1,1]&&m[0,0]>m[2,2]){double s=Math.Sqrt(1+m[0,0]-m[1,1]-m[2,2])*2;w=(m[2,1]-m[1,2])/s;x=.25*s;y=(m[0,1]+m[1,0])/s;z=(m[0,2]+m[2,0])/s;}
        else if(m[1,1]>m[2,2]){double s=Math.Sqrt(1+m[1,1]-m[0,0]-m[2,2])*2;w=(m[0,2]-m[2,0])/s;x=(m[0,1]+m[1,0])/s;y=.25*s;z=(m[1,2]+m[2,1])/s;}
        else{double s=Math.Sqrt(1+m[2,2]-m[0,0]-m[1,1])*2;w=(m[1,0]-m[0,1])/s;x=(m[0,2]+m[2,0])/s;y=(m[1,2]+m[2,1])/s;z=.25*s;}
        return Quaternion.Normalize(new Quaternion((float)x,(float)y,(float)z,(float)w));
    }
    private static string N(double x)=>x.ToString("R",CultureInfo.InvariantCulture);
    private static string Csv(string s)=>"\""+s.Replace("\"","\"\"")+"\"";
}
