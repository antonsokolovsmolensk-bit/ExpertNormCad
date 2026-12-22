using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Objects;
using ACadSharp.Tables;
using CSMath;
using FrankenPlan;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Windows.Controls;
using System.Windows.Documents;

namespace FrankenPlan
{
    public class CadGostStampInfo
    {
        public string ProjectCode { get; set; } = "";
        public string ObjectName { get; set; } = "";
        public string DrawingTitle { get; set; } = "";
        public string Stage { get; set; } = "";
        public string Organization { get; set; } = "ООО \"Интеркарто\"";

        // Должности и фамилии
        public string Director { get; set; } = "Шутурминский Г.В.";
        public string DirectorDate { get; set; } = "";
        public string DirectorSignPath { get; set; } = "";

        public string Approver { get; set; } = "Рогаль С.В.";
        public string ApproverDate { get; set; } = "";
        public string ApproverSignPath { get; set; } = "";

        public string Author { get; set; } = "Соколов А.";
        public string AuthorDate { get; set; } = "";
        public string AuthorSignPath { get; set; } = "";

        public string Gip { get; set; } = "";
        public string GipDate { get; set; } = "";

        public string Checker { get; set; } = "";
        public string CheckerDate { get; set; } = "";

        public string NotesText { get; set; } =
            "1. Масштабный план составлен по материалам инженерно-геодезических изысканий ООО \"Интеркарто\".\n" +
            "2. Система координат МСК-25 (г. Владивосток), система высот Балтийская.\n" +
            "3. Проверка положения подземных коммуникаций производилась по архивным данным эксплуатирующих организаций по принадлежности.";
    }

    public class CadSheetTile
    {
        public int PageNumber { get; set; }
        public int Row { get; set; }
        public int Col { get; set; }
        public double MinX { get; set; }
        public double MinY { get; set; }
        public double MaxX { get; set; }
        public double MaxY { get; set; }
        public SheetFormatInfo TileFormat { get; set; } = null!;
        public bool IsLandscape { get; set; } = true;
        public int EntityCount { get; set; }
        public int TextCount { get; set; }
        public int? CustomScale { get; set; }
    }
    public class CadLayoutPlan
    {
       
        public List<CadAuditIssue> AuditIssues { get; set; } = new();
        public List<CadAuditIssue> ManualQuestions { get; set; } = new();

        public bool EnableAutoDeconflictLabels { get; set; } = false;
        
        public bool EnableTaxationGrouping { get; set; } = false;
        
        public bool ShowMiniKeyMapOnSheets { get; set; } = true;
        public Dictionary<int, TaxationRecord> TaxationRecords { get; set; } = new();

        public CadDocument Document { get; set; } = null!;
        public double WorldMinX { get; set; }
        public double WorldMinY { get; set; }
        public double WorldMaxX { get; set; }
        public double WorldMaxY { get; set; }
        public double MinTextHeightWorld { get; set; }
        public double UnitToMm { get; set; } = 1000.0;
        public int RecommendedScale { get; set; }
        public int ActiveScale { get; set; }
        public SheetFormatInfo SheetFormat { get; set; } = null!;
        public bool IsLandscape { get; set; } = true;
        public int SkippedEmptyCount { get; set; }
        public List<CadSheetTile> Tiles { get; set; } = new();
        public SatelliteOverlayData? Satellite { get; set; }
        public List<(double x1, double y1, double x2, double y2)> BoundarySegments { get; set; } = new();
        public bool HasDenseNodes { get; set; }
        public double DenseCenterX { get; set; }
        public double DenseCenterY { get; set; }
        public int DensePageNumber { get; set; }
    }
    public class CadLayoutEngine
    {
        private static readonly int[] StandardScales = { 50, 100, 150, 200, 250, 300, 400, 500, 750, 1000, 1500, 2000, 2500, 3000, 4000, 5000, 10000 };
        public CadLayoutPlan LoadAndAnalyze(string filePath, SheetFormatInfo format, bool landscape, int? forcedScale = null, double overlapPercent = 0.0, bool coverFullPlan = false, IReadOnlyList<(double X, double Y)>? projectBoundary = null)
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            CadDocument doc = ext == ".dwg"
                ? DwgReader.Read(filePath)
                : DxfReader.Read(filePath);
            var xs = new List<double>();
            var ys = new List<double>();
            var textHeights = new List<double>();
            var boundarySegs = new List<(double x1, double y1, double x2, double y2)>();
            bool IsBoundaryEntity(Entity ent)
            {
                if (coverFullPlan) return false;
                string layer = (ent.Layer?.Name ?? "").ToLowerInvariant();
                if (layer.Contains("границ") || layer.Contains("отвод") || layer.Contains("полос") ||
                    layer.Contains("зона") || layer.Contains("красн") || layer.Contains("proj") ||
                    layer.Contains("участ") || layer.Contains("контур"))
                    return true;
                var c = GetEntityColor(ent, false);
                bool isRed = c.Red > 165 && c.Green < 85 && c.Blue < 85;
                bool isBlue = c.Blue > 155 && c.Red < 85 && c.Green < 130;
                bool isMagenta = c.Red > 135 && c.Blue > 135 && c.Green < 95;
                return isRed || isBlue || isMagenta;
            }
            void AddPt(double x, double y)
            {
                if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y)) return;
                xs.Add(x);
                ys.Add(y);
            }
            foreach (var ent in doc.Entities)
            {
                switch (ent)
                {
                    case Line line:
                        AddPt(line.StartPoint.X, line.StartPoint.Y);
                        AddPt(line.EndPoint.X, line.EndPoint.Y);
                        if (IsBoundaryEntity(line))
                            boundarySegs.Add((line.StartPoint.X, line.StartPoint.Y, line.EndPoint.X, line.EndPoint.Y));
                        break;
                    case LwPolyline lw when lw.Vertices.Count > 0:
                        bool bLw = IsBoundaryEntity(lw);
                        for (int i = 0; i < lw.Vertices.Count; i++)
                        {
                            var v1 = lw.Vertices[i].Location;
                            AddPt(v1.X, v1.Y);
                            if (bLw && i + 1 < lw.Vertices.Count)
                            {
                                var v2 = lw.Vertices[i + 1].Location;
                                boundarySegs.Add((v1.X, v1.Y, v2.X, v2.Y));
                            }
                        }
                        if (bLw && lw.IsClosed && lw.Vertices.Count > 2)
                        {
                            var vLast = lw.Vertices[^1].Location;
                            var vFirst = lw.Vertices[0].Location;
                            boundarySegs.Add((vLast.X, vLast.Y, vFirst.X, vFirst.Y));
                        }
                        break;
                    case Polyline2D p2 when p2.Vertices.Count > 0:
                        bool bP2 = IsBoundaryEntity(p2);
                        for (int i = 0; i < p2.Vertices.Count; i++)
                        {
                            var v1 = p2.Vertices[i].Location;
                            AddPt(v1.X, v1.Y);
                            if (bP2 && i + 1 < p2.Vertices.Count)
                            {
                                var v2 = p2.Vertices[i + 1].Location;
                                boundarySegs.Add((v1.X, v1.Y, v2.X, v2.Y));
                            }
                        }
                        break;
                    case Circle c:
                        AddPt(c.Center.X, c.Center.Y);
                        break;
                    case TextEntity txt:
                        AddPt(txt.InsertPoint.X, txt.InsertPoint.Y);
                        if (txt.Height > 0.01) textHeights.Add(txt.Height);
                        break;
                    case MText mtxt:
                        AddPt(mtxt.InsertPoint.X, mtxt.InsertPoint.Y);
                        if (mtxt.Height > 0.01) textHeights.Add(mtxt.Height);
                        break;
                    case Insert ins:
                        AddPt(ins.InsertPoint.X, ins.InsertPoint.Y);
                        break;
                }
            }
            // Если ExpertNormCAD передал фактическую границу проекта, используем её
            // вместо повторного угадывания контура по именам CAD-слоёв.
            if (projectBoundary != null && projectBoundary.Count >= 3)
            {
                boundarySegs.Clear();
                for (int i = 0; i < projectBoundary.Count; i++)
                {
                    var p1 = projectBoundary[i];
                    var p2 = projectBoundary[(i + 1) % projectBoundary.Count];
                    boundarySegs.Add((p1.X, p1.Y, p2.X, p2.Y));
                }
            }

            if (xs.Count == 0 || ys.Count == 0)
                throw new InvalidOperationException("Чертёж пуст или не содержит поддерживаемых примитивов.");
            xs.Sort();
            ys.Sort();
            double minX = xs[0], maxX = xs[^1];
            double minY = ys[0], maxY = ys[^1];
            if (!coverFullPlan && xs.Count > 50)
            {
                int pLow = (int)(xs.Count * 0.015);
                int pHigh = (int)(xs.Count * 0.985);
                double coreSpanX = Math.Max(10.0, xs[pHigh] - xs[pLow]);
                double coreSpanY = Math.Max(10.0, ys[pHigh] - ys[pLow]);
                if (xs[pLow] - minX > coreSpanX * 0.5) minX = xs[pLow];
                if (maxX - xs[pHigh] > coreSpanX * 0.5) maxX = xs[pHigh];
                if (ys[pLow] - minY > coreSpanY * 0.5) minY = ys[pLow];
                if (maxY - ys[pHigh] > coreSpanY * 0.5) maxY = ys[pHigh];
            }
            double minTextH = 1.0;
            if (textHeights.Count > 0)
            {
                textHeights.Sort();
                minTextH = textHeights[(int)(textHeights.Count * 0.1)];
            }
            bool isMeters = (maxX - minX) < 10000 && minTextH < 20.0;
            double unitToMm = isMeters ? 1000.0 : 1.0;
            int requiredBoundarySegments = projectBoundary != null && projectBoundary.Count >= 3 ? 3 : 4;
            if (!coverFullPlan && boundarySegs.Count >= requiredBoundarySegments)
            {
                double buf5m = isMeters ? 5.0 : 5000.0;
                double bMinX = boundarySegs.Min(s => Math.Min(s.x1, s.x2)) - buf5m;
                double bMaxX = boundarySegs.Max(s => Math.Max(s.x1, s.x2)) + buf5m;
                double bMinY = boundarySegs.Min(s => Math.Min(s.y1, s.y2)) - buf5m;
                double bMaxY = boundarySegs.Max(s => Math.Max(s.y1, s.y2)) + buf5m;
                bool isSmallPlan = (maxX - minX) < (isMeters ? 600.0 : 600000.0) &&
                                   (maxY - minY) < (isMeters ? 600.0 : 600000.0);
                if (!isSmallPlan)
                {
                    minX = bMinX;
                    maxX = bMaxX;
                    minY = bMinY;
                    maxY = bMaxY;
                }
                else
                {
                    minX = Math.Min(minX, bMinX);
                    maxX = Math.Max(maxX, bMaxX);
                    minY = Math.Min(minY, bMinY);
                    maxY = Math.Max(maxY, bMaxY);
                }
            }
            else if (coverFullPlan)
            {
                double padAll = isMeters ? 8.0 : 8000.0;
                minX -= padAll;
                maxX += padAll;
                minY -= padAll;
                maxY += padAll;
            }
            if (minX >= maxX || minY >= maxY)
                throw new InvalidOperationException("Не удалось определить рабочие границы чертежа.");
            double maxReadableScale = (minTextH * unitToMm) / 1.8;
            int recScale = StandardScales.FirstOrDefault(s => s >= maxReadableScale);
            if (recScale == 0) recScale = 500;
            if (textHeights.Count == 0) recScale = 500;
            int activeScale = forcedScale ?? recScale;
            bool isAutoHybrid = format.Name.StartsWith("Гибрид");
            var plan = new CadLayoutPlan
            {
                Document = doc,
                WorldMinX = minX,
                WorldMinY = minY,
                WorldMaxX = maxX,
                WorldMaxY = maxY,
                MinTextHeightWorld = minTextH,
                UnitToMm = unitToMm,
                RecommendedScale = recScale,
                ActiveScale = activeScale,
                SheetFormat = format,
                IsLandscape = landscape,
                BoundarySegments = boundarySegs
            };
            BuildSheetGrid(plan, unitToMm, overlapPercent, isAutoHybrid);
            if (plan.Tiles.Count == 1)
            {
                var t = plan.Tiles.First();
                double stampShiftY = (28.0 * plan.ActiveScale) / plan.UnitToMm;
                var b = GetContentBoundsInBox(plan.Document, plan.WorldMinX - 500, plan.WorldMinY - 500, plan.WorldMaxX + 500, plan.WorldMaxY + 500);
                if (b.maxX > b.minX && b.maxY > b.minY)
                {
                    double cx = (b.minX + b.maxX) * 0.5;
                    double cy = (b.minY + b.maxY) * 0.5 - stampShiftY;
                    double curW = t.MaxX - t.MinX;
                    double curH = t.MaxY - t.MinY;
                    t.MinX = cx - curW * 0.5;
                    t.MaxX = cx + curW * 0.5;
                    t.MinY = cy - curH * 0.5;
                    t.MaxY = cy + curH * 0.5;
                    plan.WorldMinX = t.MinX;
                    plan.WorldMaxX = t.MaxX;
                    plan.WorldMinY = t.MinY;
                    plan.WorldMaxY = t.MaxY;
                }
            }
            return plan;
        }

        public CadSheetTile? FindTileAt(CadLayoutPlan plan, double worldX, double worldY)
        {
            if (plan == null) return null;
            return plan.Tiles.LastOrDefault(t =>
                worldX >= t.MinX && worldX <= t.MaxX &&
                worldY >= t.MinY && worldY <= t.MaxY);
        }
        public void MoveTileBy(CadLayoutPlan plan, CadSheetTile tile, double dx, double dy, bool snapToNeighbors = false)
        {
            if (plan == null || tile == null) return;
            tile.MinX += dx;
            tile.MaxX += dx;
            tile.MinY += dy;
            tile.MaxY += dy;
            if (snapToNeighbors)
                SnapTileToNeighbors(plan, tile);
            plan.WorldMinX = Math.Min(plan.WorldMinX, tile.MinX);
            plan.WorldMaxX = Math.Max(plan.WorldMaxX, tile.MaxX);
            plan.WorldMinY = Math.Min(plan.WorldMinY, tile.MinY);
            plan.WorldMaxY = Math.Max(plan.WorldMaxY, tile.MaxY);
        }
        public void AddManualTileAt(CadLayoutPlan plan, double worldX, double worldY, SheetFormatInfo format, bool isLandscape)
        {
            if (plan == null) return;
            double mmW = isLandscape ? Math.Max(format.WidthMm, format.HeightMm) : Math.Min(format.WidthMm, format.HeightMm);
            double mmH = isLandscape ? Math.Min(format.WidthMm, format.HeightMm) : Math.Max(format.WidthMm, format.HeightMm);

            // Та же рабочая высота за вычетом полей и резерва под штамп ГОСТ, что и в BuildSheetGrid
            double workMmW = Math.Max(60.0, mmW - 25.0);
            double workMmH = Math.Abs(mmH - 297.0) < 5.0 ? 225.0 : Math.Max(60.0, mmH - 72.0);

            double tileW = (workMmW * plan.ActiveScale) / plan.UnitToMm;
            double tileH = (workMmH * plan.ActiveScale) / plan.UnitToMm;
            var newTile = new CadSheetTile
            {
                MinX = worldX - tileW * 0.5,
                MaxX = worldX + tileW * 0.5,
                MinY = worldY - tileH * 0.5,
                MaxY = worldY + tileH * 0.5,
                TileFormat = format,
                IsLandscape = isLandscape
            };
            SnapTileToNeighbors(plan, newTile);
            plan.Tiles.Add(newTile);
            plan.WorldMinX = Math.Min(plan.WorldMinX, newTile.MinX);
            plan.WorldMaxX = Math.Max(plan.WorldMaxX, newTile.MaxX);
            plan.WorldMinY = Math.Min(plan.WorldMinY, newTile.MinY);
            plan.WorldMaxY = Math.Max(plan.WorldMaxY, newTile.MaxY);
            RenumberTiles(plan);
        }

        public bool RemoveTileAt(CadLayoutPlan plan, double worldX, double worldY)
        {
            if (plan == null || plan.Tiles.Count <= 1) return false;
            var hit = FindTileAt(plan, worldX, worldY);
            if (hit == null) return false;
            plan.Tiles.Remove(hit);
            RenumberTiles(plan);
            return true;
        }
        private static void SnapTileToNeighbors(CadLayoutPlan plan, CadSheetTile tile)
        {
            double tileW = tile.MaxX - tile.MinX;
            double tileH = tile.MaxY - tile.MinY;
            double snapDist = Math.Min(tileW, tileH) * 0.03;
            double overlapX = tileW * 0.10;
            double overlapY = tileH * 0.10;
            foreach (var t in plan.Tiles)
            {
                if (t == tile) continue;
                if (Math.Abs(tile.MinX - (t.MaxX - overlapX)) < snapDist)
                {
                    tile.MinX = t.MaxX - overlapX;
                    tile.MaxX = tile.MinX + tileW;
                }
                else if (Math.Abs(tile.MaxX - (t.MinX + overlapX)) < snapDist)
                {
                    tile.MaxX = t.MinX + overlapX;
                    tile.MinX = tile.MaxX - tileW;
                }
                if (Math.Abs(tile.MaxY - (t.MinY + overlapY)) < snapDist)
                {
                    tile.MaxY = t.MinY + overlapY;
                    tile.MinY = tile.MaxY - tileH;
                }
                else if (Math.Abs(tile.MinY - (t.MaxY - overlapY)) < snapDist)
                {
                    tile.MinY = t.MaxY - overlapY;
                    tile.MaxY = tile.MinY + tileH;
                }
            }
        }
        private static void RenumberTiles(CadLayoutPlan plan)
        {
            for (int i = 0; i < plan.Tiles.Count; i++)
                plan.Tiles[i].PageNumber = i + 1;
        }
        private void CenterTilesOnActualContent(CadDocument doc, System.Collections.Generic.List<CadSheetTile> tiles)
        {
            foreach (var t in tiles)
            {
                double tileW = t.MaxX - t.MinX;
                double tileH = t.MaxY - t.MinY;
                double cMinX = double.MaxValue, cMinY = double.MaxValue;
                double cMaxX = double.MinValue, cMaxY = double.MinValue;
                void CheckPt(double x, double y)
                {
                    if (x >= t.MinX && x <= t.MaxX && y >= t.MinY && y <= t.MaxY)
                    {
                        if (x < cMinX) cMinX = x;
                        if (y < cMinY) cMinY = y;
                        if (x > cMaxX) cMaxX = x;
                        if (y > cMaxY) cMaxY = y;
                    }
                }
                foreach (var ent in doc.Entities)
                {
                    switch (ent)
                    {
                        case Line l:
                            CheckPt(l.StartPoint.X, l.StartPoint.Y);
                            CheckPt(l.EndPoint.X, l.EndPoint.Y);
                            break;
                        case LwPolyline lw:
                            foreach (var v in lw.Vertices) CheckPt(v.Location.X, v.Location.Y);
                            break;
                        case Circle c:
                            CheckPt(c.Center.X, c.Center.Y);
                            break;
                        case TextEntity txt:
                            CheckPt(txt.InsertPoint.X, txt.InsertPoint.Y);
                            break;
                        case Insert ins:
                            CheckPt(ins.InsertPoint.X, ins.InsertPoint.Y);
                            break;
                    }
                }
                if (cMinX < cMaxX && cMinY < cMaxY)
                {
                    double contentW = cMaxX - cMinX;
                    double contentH = cMaxY - cMinY;
                    // Если объекты занимают меньше 70% ширины или высоты листа — центрируем лист по ним
                    if (contentW < tileW * 0.75)
                    {
                        double centerX = (cMinX + cMaxX) / 2.0;
                        t.MinX = centerX - tileW / 2.0;
                        t.MaxX = centerX + tileW / 2.0;
                    }
                    if (contentW < tileW * 0.75)
                    {
                        double centerX = (cMinX + cMaxX) / 2.0;
                        t.MinX = centerX - tileW / 2.0;
                        t.MaxX = centerX + tileW / 2.0;
                    }
                }
            }
        }
        private int CountEntitiesInBox(CadDocument doc, double minX, double minY, double maxX, double maxY)
        {
            int count = 0;
            bool InBox(double x, double y) => x >= minX && x <= maxX && y >= minY && y <= maxY;
            foreach (var ent in doc.Entities)
            {
                switch (ent)
                {
                    case Line l:
                        double lx1 = Math.Min(l.StartPoint.X, l.EndPoint.X), lx2 = Math.Max(l.StartPoint.X, l.EndPoint.X);
                        double ly1 = Math.Min(l.StartPoint.Y, l.EndPoint.Y), ly2 = Math.Max(l.StartPoint.Y, l.EndPoint.Y);
                        if (lx2 >= minX && lx1 <= maxX && ly2 >= minY && ly1 <= maxY) count++;
                        break;
                    case LwPolyline lw:
                        for (int i = 0; i < lw.Vertices.Count; i++)
                        {
                            var v1 = lw.Vertices[i].Location;
                            if (InBox(v1.X, v1.Y)) { count++; break; }
                            if (i + 1 < lw.Vertices.Count)
                            {
                                var v2 = lw.Vertices[i + 1].Location;
                                if (Math.Max(v1.X, v2.X) >= minX && Math.Min(v1.X, v2.X) <= maxX &&
                                    Math.Max(v1.Y, v2.Y) >= minY && Math.Min(v1.Y, v2.Y) <= maxY)
                                { count++; break; }
                            }
                        }
                        break;
                    case Polyline2D p2:
                        if (p2.Vertices.Any(v => InBox(v.Location.X, v.Location.Y))) count++;
                        break;
                    case Circle c:
                        if (c.Center.X + c.Radius >= minX && c.Center.X - c.Radius <= maxX &&
                            c.Center.Y + c.Radius >= minY && c.Center.Y - c.Radius <= maxY) count++;
                        break;
                    case TextEntity txt:
                        if (InBox(txt.InsertPoint.X, txt.InsertPoint.Y)) count += 2;
                        break;
                    case MText mtxt:
                        if (InBox(mtxt.InsertPoint.X, mtxt.InsertPoint.Y)) count += 2;
                        break;
                    case Insert ins:
                        if (InBox(ins.InsertPoint.X, ins.InsertPoint.Y)) count++;
                        break;
                }
            }
            return count;
        }

        private void BuildSheetGrid(CadLayoutPlan plan, double unitToMm, double overlapPercent, bool isAutoHybrid)
        {
            var allFormats = SheetFormatInfo.GetStandardFormats();
            var baseFmt = isAutoHybrid
                ? allFormats.First(f => f.Name.StartsWith("А3 "))
                : plan.SheetFormat;
            plan.Tiles.Clear();
            plan.SkippedEmptyCount = 0;
            double buf5m = (5.0 * 1000.0) / unitToMm;
            bool hasBoundary = plan.BoundarySegments != null && plan.BoundarySegments.Count >= 4;
            bool IntersectsBoundaryCorridor(double minX, double minY, double maxX, double maxY)
            {
                if (!hasBoundary) return true;
                double eMinX = minX - buf5m, eMaxX = maxX + buf5m;
                double eMinY = minY - buf5m, eMaxY = maxY + buf5m;
                foreach (var s in plan.BoundarySegments)
                {
                    if (Math.Max(s.x1, s.x2) < eMinX || Math.Min(s.x1, s.x2) > eMaxX ||
                        Math.Max(s.y1, s.y2) < eMinY || Math.Min(s.y1, s.y2) > eMaxY)
                        continue;
                    double dx = s.x2 - s.x1, dy = s.y2 - s.y1;
                    double t0 = 0.0, t1 = 1.0;
                    bool Clip(double p, double q)
                    {
                        if (Math.Abs(p) < 1e-12) return q >= 0;
                        double r = q / p;
                        if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
                        else { if (r < t0) return false; if (r < t1) t1 = r; }
                        return true;
                    }
                    if (Clip(-dx, s.x1 - eMinX) && Clip(dx, eMaxX - s.x1) &&
                        Clip(-dy, s.y1 - eMinY) && Clip(dy, eMaxY - s.y1) && t0 <= t1)
                        return true;
                }
                return false;
            }
            double cellW_mm = isAutoHybrid ? 210.0 : ((plan.IsLandscape ? Math.Max(baseFmt.WidthMm, baseFmt.HeightMm) : Math.Min(baseFmt.WidthMm, baseFmt.HeightMm)) - 25.0);
            double cellH_mm = isAutoHybrid ? 225.0 : Math.Max(60.0, (plan.IsLandscape ? Math.Min(baseFmt.WidthMm, baseFmt.HeightMm) : Math.Max(baseFmt.WidthMm, baseFmt.HeightMm)) - 35.0);

            double cellW = (cellW_mm * plan.ActiveScale) / unitToMm;
            double cellH = (cellH_mm * plan.ActiveScale) / unitToMm;
            int rows = Math.Max(1, (int)Math.Ceiling((plan.WorldMaxY - plan.WorldMinY) / cellH));
            int cols = Math.Max(1, (int)Math.Ceiling((plan.WorldMaxX - plan.WorldMinX) / cellW));
            var active = new bool[rows, cols];
            var used = new bool[rows, cols];
            for (int r = 0; r < rows; r++)
            {
                double maxY = plan.WorldMaxY - r * cellH;
                double minY = maxY - cellH;
                for (int c = 0; c < cols; c++)
                {
                    double minX = plan.WorldMinX + c * cellW;
                    double maxX = minX + cellW;
                    if (!IntersectsBoundaryCorridor(minX, minY, maxX, maxY))
                    {
                        plan.SkippedEmptyCount++;
                        continue;
                    }
                    var b = GetContentBoundsInBox(plan.Document, minX, minY, maxX, maxY);
                    if (b.maxX > b.minX && b.maxY > b.minY)
                        active[r, c] = true;
                    else
                        plan.SkippedEmptyCount++;
                }
            }
            var fmtA4 = allFormats.First(f => f.Name.StartsWith("А4 "));
            var fmtA3 = allFormats.First(f => f.Name.StartsWith("А3 "));
            var fmtA4x3 = allFormats.FirstOrDefault(f => f.Name.StartsWith("А4×3")) ?? fmtA3;
            var fmtA4x4 = allFormats.FirstOrDefault(f => f.Name.StartsWith("А4×4")) ?? fmtA4x3;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (!active[r, c] || used[r, c]) continue;
                    int runH = 1;
                    int runV = 1;
                    if (isAutoHybrid)
                    {
                        while (runH < 4 && c + runH < cols && active[r, c + runH] && !used[r, c + runH])
                            runH++;
                        while (runV < 3 && r + runV < rows && active[r + runV, c] && !used[r + runV, c])
                            runV++;
                    }
                    double minX = plan.WorldMinX + c * cellW;
                    double maxY = plan.WorldMaxY - r * cellH;
                    if (isAutoHybrid && runH >= 2 && runH >= runV)
                    {
                        for (int k = 0; k < runH; k++) used[r, c + k] = true;
                        var fmt = runH >= 4 ? fmtA4x4 : (runH == 3 ? fmtA4x3 : fmtA3);
                        plan.Tiles.Add(new CadSheetTile
                        {
                            Row = r + 1,
                            Col = c + 1,
                            MinX = minX,
                            MaxX = minX + cellW * runH,
                            MaxY = maxY,
                            MinY = maxY - cellH,
                            TileFormat = fmt,
                            IsLandscape = true,
                            EntityCount = 5
                        });
                    }
                    else if (isAutoHybrid && runV >= 2)
                    {
                        for (int k = 0; k < runV; k++) used[r + k, c] = true;
                        var fmt = runV == 3 ? fmtA4x4 : fmtA4x3;
                        plan.Tiles.Add(new CadSheetTile
                        {
                            Row = r + 1,
                            Col = c + 1,
                            MinX = minX,
                            MaxX = minX + cellW,
                            MaxY = maxY,
                            MinY = maxY - cellH * runV,
                            TileFormat = fmt,
                            IsLandscape = false,
                            EntityCount = 5
                        });
                    }
                    else
                    {
                        used[r, c] = true;
                        double maxX = minX + cellW;
                        double minY = maxY - cellH;
                        var fmt = baseFmt;
                        bool land = plan.IsLandscape;
                        if (isAutoHybrid)
                        {
                            var b = GetContentBoundsInBox(plan.Document, minX, minY, maxX, maxY);
                            double sw_mm = ((b.maxX - b.minX) * unitToMm) / plan.ActiveScale + 28.0;
                            double sh_mm = ((b.maxY - b.minY) * unitToMm) / plan.ActiveScale + 30.0;
                            fmt = (Math.Max(sw_mm, sh_mm) <= 297.0 && Math.Min(sw_mm, sh_mm) <= 210.0) ? fmtA4 : fmtA3;
                            land = sw_mm >= sh_mm;
                        }
                        plan.Tiles.Add(new CadSheetTile
                        {
                            Row = r + 1,
                            Col = c + 1,
                            MinX = minX,
                            MaxX = maxX,
                            MaxY = maxY,
                            MinY = minY,
                            TileFormat = fmt,
                            IsLandscape = land,
                            EntityCount = 5
                        });
                    }
                }
            }
            for (int i = 0; i < plan.Tiles.Count; i++)
                plan.Tiles[i].PageNumber = i + 1;
            plan.HasDenseNodes = false;
            int maxTextsOnTile = 0;
            double maxDensity = 0;
            for (int i = 0; i < plan.Tiles.Count; i++)
            {
                var t = plan.Tiles[i];
                t.PageNumber = i + 1;
                int tCount = 0;
                double sumX = 0, sumY = 0;
                foreach (var ent in plan.Document.Entities)
                {
                    double tx = 0, ty = 0;
                    bool isTxt = false;
                    if (ent is TextEntity te && !string.IsNullOrWhiteSpace(te.Value))
                    { tx = te.InsertPoint.X; ty = te.InsertPoint.Y; isTxt = true; }
                    else if (ent is MText mte && !string.IsNullOrWhiteSpace(mte.Value))
                    { tx = mte.InsertPoint.X; ty = mte.InsertPoint.Y; isTxt = true; }
                    if (isTxt && tx >= t.MinX && tx <= t.MaxX && ty >= t.MinY && ty <= t.MaxY)
                    {
                        tCount++;
                        sumX += tx;
                        sumY += ty;
                    }
                }
                t.TextCount = tCount;
                double areaDm2 = Math.Max(1.0, (t.TileFormat.WidthMm * t.TileFormat.HeightMm) / 10000.0);
                double density = tCount / areaDm2;
                if (density > maxDensity)
                {
                    maxDensity = density;
                    plan.DensePageNumber = t.PageNumber;
                    plan.DenseCenterX = tCount > 0 ? (sumX / tCount) : (t.MinX + t.MaxX) * 0.5;
                    plan.DenseCenterY = tCount > 0 ? (sumY / tCount) : (t.MinY + t.MaxY) * 0.5;
                }
                }
        plan.HasDenseNodes = maxDensity >= 8.5;
        }
        private (double minX, double minY, double maxX, double maxY) GetContentBoundsInBox(CadDocument doc, double bMinX, double bMinY, double bMaxX, double bMaxY)
        {
            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            int hits = 0;
            void Check(double x, double y)
            {
                if (x >= bMinX && x <= bMaxX && y >= bMinY && y <= bMaxY)
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                    hits++;
                }
            }
            void CheckSegment(double x1, double y1, double x2, double y2)
            {
                if (Math.Max(x1, x2) < bMinX || Math.Min(x1, x2) > bMaxX ||
                    Math.Max(y1, y2) < bMinY || Math.Min(y1, y2) > bMaxY)
                    return;
                Check(x1, y1);
                Check(x2, y2);
                double dx = x2 - x1;
                double dy = y2 - y1;
                double t0 = 0.0, t1 = 1.0;
                bool ClipTest(double p, double q)
                {
                    if (Math.Abs(p) < 1e-12) return q >= 0;
                    double r = q / p;
                    if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
                    else { if (r < t0) return false; if (r < t1) t1 = r; }
                    return true;
                }
                if (ClipTest(-dx, x1 - bMinX) && ClipTest(dx, bMaxX - x1) &&
                    ClipTest(-dy, y1 - bMinY) && ClipTest(dy, bMaxY - y1) && t0 <= t1)
                {
                    Check(x1 + t0 * dx, y1 + t0 * dy);
                    Check(x1 + t1 * dx, y1 + t1 * dy);
                }
            }
            foreach (var ent in doc.Entities)
            {
                switch (ent)
                {
                    case Line l:
                        CheckSegment(l.StartPoint.X, l.StartPoint.Y, l.EndPoint.X, l.EndPoint.Y);
                        break;
                    case LwPolyline lw when lw.Vertices.Count > 0:
                        for (int i = 0; i < lw.Vertices.Count; i++)
                        {
                            var v1 = lw.Vertices[i].Location;
                            Check(v1.X, v1.Y);
                            if (i + 1 < lw.Vertices.Count)
                            {
                                var v2 = lw.Vertices[i + 1].Location;
                                CheckSegment(v1.X, v1.Y, v2.X, v2.Y);
                            }
                        }
                        break;
                    case Polyline2D p2 when p2.Vertices.Count > 0:
                        for (int i = 0; i < p2.Vertices.Count; i++)
                        {
                            var v1 = p2.Vertices[i].Location;
                            Check(v1.X, v1.Y);
                            if (i + 1 < p2.Vertices.Count)
                            {
                                var v2 = p2.Vertices[i + 1].Location;
                                CheckSegment(v1.X, v1.Y, v2.X, v2.Y);
                            }
                        }
                        break;
                    case Circle c:
                        if (c.Center.X + c.Radius >= bMinX && c.Center.X - c.Radius <= bMaxX &&
                            c.Center.Y + c.Radius >= bMinY && c.Center.Y - c.Radius <= bMaxY)
                            Check(Math.Clamp(c.Center.X, bMinX, bMaxX), Math.Clamp(c.Center.Y, bMinY, bMaxY));
                        break;
                    case TextEntity t when !string.IsNullOrWhiteSpace(t.Value):
                        Check(t.InsertPoint.X, t.InsertPoint.Y);
                        break;
                    case MText mt when !string.IsNullOrWhiteSpace(mt.Value):
                        Check(mt.InsertPoint.X, mt.InsertPoint.Y);
                        break;
                    case Insert ins:
                        Check(ins.InsertPoint.X, ins.InsertPoint.Y);
                        break;
                }
            }
            if (hits < 2) return (double.MaxValue, double.MaxValue, double.MinValue, double.MinValue);
            return (minX, minY, maxX, maxY);
        }
        public byte[] RenderOverviewWithGridPng(CadLayoutPlan plan)
        {
            double viewMinX = plan.Tiles.Count > 0 ? Math.Min(plan.WorldMinX, plan.Tiles.Min(t => t.MinX)) : plan.WorldMinX;
            double viewMinY = plan.Tiles.Count > 0 ? Math.Min(plan.WorldMinY, plan.Tiles.Min(t => t.MinY)) : plan.WorldMinY;
            double viewMaxX = plan.Tiles.Count > 0 ? Math.Max(plan.WorldMaxX, plan.Tiles.Max(t => t.MaxX)) : plan.WorldMaxX;
            double viewMaxY = plan.Tiles.Count > 0 ? Math.Max(plan.WorldMaxY, plan.Tiles.Max(t => t.MaxY)) : plan.WorldMaxY;
            int imgW = 1600;
            double aspect = (viewMaxY - viewMinY) / Math.Max(1e-6, viewMaxX - viewMinX);
            int imgH = Math.Clamp((int)(imgW * aspect), 600, 1600);
            using var surface = SKSurface.Create(new SKImageInfo(imgW, imgH));
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.White);
            double pad = 45;
            double scale = Math.Min((imgW - pad * 2) / (viewMaxX - viewMinX),
                                    (imgH - pad * 2) / (viewMaxY - viewMinY));
            float ToPxX(double wx) => (float)(pad + (wx - viewMinX) * scale);
            float ToPxY(double wy) => (float)(imgH - pad - (wy - viewMinY) * scale);
            SatelliteOverlayEngine.DrawSatelliteUnderlay(canvas, plan.Satellite, ToPxX, ToPxY);

            var suppressedTrees = ComputeTaxationSuppressedPoints(plan);
            DrawCadVectorGeometry(canvas, plan.Document, ToPxX, ToPxY, scale, suppressedTrees, plan.UnitToMm);
            DrawSmartDeconflictedTexts(canvas, plan.Document, ToPxX, ToPxY, scale, 3.2f, new SKRect(0, 0, imgW, imgH), plan.EnableAutoDeconflictLabels, plan.EnableTaxationGrouping, plan.UnitToMm, plan.TaxationRecords);

            using var gridPaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.5f,
                PathEffect = SKPathEffect.CreateDash(new float[] { 12, 6 }, 0)
            };
            using var badgeBg = new SKPaint { Style = SKPaintStyle.Fill };
            using var badgeTxt = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var badgeFont = new SKFont(SKTypeface.Default, 15);
            foreach (var t in plan.Tiles)
            {
                float x1 = ToPxX(t.MinX);
                float y1 = ToPxY(t.MaxY);
                float x2 = ToPxX(t.MaxX);
                float y2 = ToPxY(t.MinY);
                bool isBig = t.TileFormat.Name.StartsWith("А1") || t.TileFormat.Name.StartsWith("А0");
                gridPaint.Color = isBig ? new SKColor(120, 30, 200, 230) : new SKColor(15, 95, 210, 220);
                badgeBg.Color = gridPaint.Color;
                string shortFmt = t.TileFormat.Name.Split(' ').FirstOrDefault() ?? "";
                string badgeLabel = (t.CustomScale.HasValue && t.CustomScale.Value != plan.ActiveScale)
                    ? $"Л.{t.PageNumber} ({shortFmt} 1:{t.CustomScale.Value})"
                    : $"Л.{t.PageNumber} ({shortFmt})";
                float labelW = badgeFont.MeasureText(badgeLabel) + 14f;
                canvas.DrawRect(x1, y1, x2 - x1, y2 - y1, gridPaint);
                canvas.DrawRect(x1 + 4, y1 + 4, labelW, 24, badgeBg);
                canvas.DrawText(badgeLabel, x1 + 10, y1 + 21, SKTextAlign.Left, badgeFont, badgeTxt);
            }

            CadDataAuditor.DrawAuditMarkers(canvas, plan.AuditIssues, ToPxX, ToPxY);
            CadDataAuditor.DrawManualQuestionMarkers(canvas, plan.ManualQuestions, ToPxX, ToPxY, 1.0f);

            using var img = surface.Snapshot();
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        private static string ToAcadUnicodeEscapes(string? text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new System.Text.StringBuilder(text.Length * 2);
            foreach (char ch in text)
            {
                if (ch > 127)
                    sb.Append($"\\U+{(int)ch:X4}");
                else
                    sb.Append(ch);
            }
            return sb.ToString();
        }
        public void ExportAlbumToCadFile(CadLayoutPlan plan, CadGostStampInfo stamp, string cadPath)
        {
            if (!LicenseManager.IsActivated)
                throw new InvalidOperationException("Экспорт в редактируемые форматы AutoCAD (DWG / DXF) доступен только после активации лицензии.");

            CadDocument doc = plan.Document;
            try { doc.Header.CodePage = "ANSI_1251"; } catch { }
            foreach (var ent in doc.Entities)
            {
                if (ent is TextEntity te && !string.IsNullOrEmpty(te.Value))
                    te.Value = ToAcadUnicodeEscapes(te.Value);
                else if (ent is MText mte && !string.IsNullOrEmpty(mte.Value))
                    mte.Value = ToAcadUnicodeEscapes(mte.Value);
            }
            string layerName = ToAcadUnicodeEscapes("SCANMERGE_РАМКИ_ГОСТ");
            var gostLayer = doc.Layers.FirstOrDefault(l => l.Name == layerName);
            if (gostLayer == null)
            {
                gostLayer = new Layer(layerName) { Color = new Color(7) };
                doc.Layers.Add(gostLayer);
            }
            void AddCadLine(double x1, double y1, double x2, double y2, Layer layer, short colorIdx = 256) =>
                doc.Entities.Add(new Line(new XYZ(x1, y1, 0), new XYZ(x2, y2, 0))
                {
                    Layer = layer,
                    Color = colorIdx == 256 ? Color.ByLayer : new Color(colorIdx)
                });
            void AddCadRect(double x1, double y1, double x2, double y2, Layer layer, short colorIdx = 256)
            {
                AddCadLine(x1, y1, x2, y1, layer, colorIdx);
                AddCadLine(x2, y1, x2, y2, layer, colorIdx);
                AddCadLine(x2, y2, x1, y2, layer, colorIdx);
                AddCadLine(x1, y2, x1, y1, layer, colorIdx);
            }
            void AddCadText(string txt, double x, double y, double hMm, Layer layer, short colorIdx = 256, double rotDeg = 0)
            {
                if (string.IsNullOrWhiteSpace(txt)) return;
                double worldH = (hMm * plan.ActiveScale) / plan.UnitToMm;
                doc.Entities.Add(new TextEntity
                {
                    Value = ToAcadUnicodeEscapes(txt),
                    InsertPoint = new XYZ(x, y, 0),
                    Height = worldH,
                    Rotation = rotDeg * Math.PI / 180.0,
                    Layer = layer,
                    Color = colorIdx == 256 ? Color.ByLayer : new Color(colorIdx)
                });
            }
            int totalPages = plan.Tiles.Count;
            foreach (var tile in plan.Tiles)
            {
                int tileScale = tile.CustomScale ?? plan.ActiveScale;
                double mToWorld = tileScale / plan.UnitToMm;
                AddCadRect(tile.MinX, tile.MinY, tile.MaxX, tile.MaxY, gostLayer);
                AddCadRect(tile.MinX - 20 * mToWorld, tile.MinY - 5 * mToWorld, tile.MaxX + 5 * mToWorld, tile.MaxY + 5 * mToWorld, gostLayer);
                double sx = tile.MaxX - 185 * mToWorld;
                double sy = tile.MinY;
                AddCadRect(sx, sy, tile.MaxX, sy + 55 * mToWorld, gostLayer);
                AddCadLine(sx + 65 * mToWorld, sy, sx + 65 * mToWorld, sy + 55 * mToWorld, gostLayer);
                AddCadLine(sx + 135 * mToWorld, sy, sx + 135 * mToWorld, sy + 40 * mToWorld, gostLayer);
                AddCadLine(sx + 65 * mToWorld, sy + 40 * mToWorld, tile.MaxX, sy + 40 * mToWorld, gostLayer);
                AddCadLine(sx + 65 * mToWorld, sy + 20 * mToWorld, tile.MaxX, sy + 20 * mToWorld, gostLayer);
                AddCadText(stamp.ProjectCode, sx + 68 * mToWorld, sy + 45 * mToWorld, 3.5, gostLayer);
                AddCadText(stamp.ObjectName, sx + 68 * mToWorld, sy + 28 * mToWorld, 3.2, gostLayer);
                AddCadText($"М 1:{tileScale}", sx + 152 * mToWorld, sy + 25 * mToWorld, 3.2, gostLayer);
                AddCadText($"Лист {tile.PageNumber} из {totalPages}", sx + 168 * mToWorld, sy + 28 * mToWorld, 2.5, gostLayer);
                AddCadText(stamp.Organization, sx + 138 * mToWorld, sy + 7 * mToWorld, 3.2, gostLayer);
                AddCadText($"Рук.: {stamp.Director}", sx + 2 * mToWorld, sy + 22 * mToWorld, 2.2, gostLayer);
                AddCadText($"Утв.: {stamp.Approver}", sx + 2 * mToWorld, sy + 17 * mToWorld, 2.2, gostLayer);
                AddCadText($"Разраб.: {stamp.Author}", sx + 2 * mToWorld, sy + 12 * mToWorld, 2.2, gostLayer);
            }

            // Выгружаем ошибки аудита высот и сетей с красными кружочками на слой SCANMERGE_ПРОВЕРКА
            if (plan.AuditIssues != null && plan.AuditIssues.Count > 0)
            {
                string checkLayerName = ToAcadUnicodeEscapes("SCANMERGE_ПРОВЕРКА");
                var checkLayer = doc.Layers.FirstOrDefault(l => l.Name == checkLayerName);
                if (checkLayer == null)
                {
                    checkLayer = new Layer(checkLayerName) { Color = new Color(1) }; // Красный ACI 1
                    doc.Layers.Add(checkLayer);
                }
                double rWorld = (6.0 * plan.ActiveScale) / plan.UnitToMm;
                foreach (var iss in plan.AuditIssues)
                {
                    doc.Entities.Add(new Circle(new XYZ(iss.X, iss.Y, 0), rWorld)
                    {
                        Layer = checkLayer,
                        Color = new Color(1)
                    });
                    AddCadText($"! #{iss.Index} {iss.Category}: {iss.Description}",
                        iss.X + rWorld * 1.15, iss.Y + rWorld * 0.4, 2.6, checkLayer, 1);
                }
            }

            // Выгружаем ручные вопросы (?1, ?2...) на отдельный синий слой SCANMERGE_ВОПРОСЫ
            if (plan.ManualQuestions != null && plan.ManualQuestions.Count > 0)
            {
                string qLayerName = ToAcadUnicodeEscapes("SCANMERGE_ВОПРОСЫ");
                var qLayer = doc.Layers.FirstOrDefault(l => l.Name == qLayerName);
                if (qLayer == null)
                {
                    qLayer = new Layer(qLayerName) { Color = new Color(5) }; // Синий ACI 5
                    doc.Layers.Add(qLayer);
                }
                double rWorld = (6.0 * plan.ActiveScale) / plan.UnitToMm;
                foreach (var q in plan.ManualQuestions)
                {
                    doc.Entities.Add(new Circle(new XYZ(q.X, q.Y, 0), rWorld)
                    {
                        Layer = qLayer,
                        Color = new Color(5)
                    });
                    string label = string.IsNullOrWhiteSpace(q.Description)
                        ? $"?{q.Index}"
                        : $"?{q.Index}: {q.Description}";
                    AddCadText(label, q.X + rWorld * 1.15, q.Y + rWorld * 0.4, 2.8, qLayer, 5);
                }
            }

            string ext = Path.GetExtension(cadPath).ToLowerInvariant();
            if (ext == ".dwg")
                DwgWriter.Write(cadPath, doc);
            else
                DxfWriter.Write(cadPath, doc);
        }

        public void ExportDenseProbeA4Pdf(CadLayoutPlan plan, CadGostStampInfo stamp, string pdfPath)
        {
            float ptPerMm = 72.0f / 25.4f;
            float pageW_pt = 297f * ptPerMm; // А4 альбомный для пробной печати
            float pageH_pt = 210f * ptPerMm;
            using var fs = File.Create(pdfPath);
            using var pdf = SKDocument.CreatePdf(fs, new SKDocumentPdfMetadata
            {
                Title = "Пробник А4 — плотный узел",
                RasterDpi = 300,
                EncodingQuality = 95
            });
            var canvas = pdf.BeginPage(pageW_pt, pageH_pt);
            canvas.Clear(SKColors.White);
            float leftMargin = 20f * ptPerMm;
            float margin5 = 5f * ptPerMm;
            float workW_pt = pageW_pt - leftMargin - margin5;
            float workH_pt = pageH_pt - margin5 * 2;
            var workRect = new SKRect(leftMargin, margin5, leftMargin + workW_pt, margin5 + workH_pt);
            double worldW = ((297.0 - 25.0) * plan.ActiveScale) / plan.UnitToMm;
            double worldH = ((210.0 - 10.0) * plan.ActiveScale) / plan.UnitToMm;
            double minX = plan.DenseCenterX - worldW * 0.5;
            double maxX = plan.DenseCenterX + worldW * 0.5;
            double minY = plan.DenseCenterY - worldH * 0.5;
            double maxY = plan.DenseCenterY + worldH * 0.5;
            canvas.Save();
            canvas.ClipRect(workRect);
            double scale = workW_pt / (maxX - minX);
            float ToPtX(double wx) => (float)(leftMargin + (wx - minX) * scale);
            float ToPtY(double wy) => (float)(margin5 + workH_pt - (wy - minY) * scale);
            // SatelliteOverlayEngine.DrawSatelliteUnderlay(canvas, plan.Satellite, ToPtX, ToPtY);
            var suppressedTrees = ComputeTaxationSuppressedPoints(plan);
            DrawCadVectorGeometry(canvas, plan.Document, ToPtX, ToPtY, scale, suppressedTrees, plan.UnitToMm);
            DrawSmartDeconflictedTexts(canvas, plan.Document, ToPtX, ToPtY, scale, ptPerMm, workRect, plan.EnableAutoDeconflictLabels, plan.EnableTaxationGrouping, plan.UnitToMm, plan.TaxationRecords);

            canvas.Restore();
            var probeStamp = new CadGostStampInfo
            {
                ProjectCode = stamp.ProjectCode,
                ObjectName = $"ПРОБНИК А4 (узел Листа {plan.DensePageNumber}) — {stamp.ObjectName}",
                Stage = stamp.Stage,
                Organization = stamp.Organization,
                Author = stamp.Author,
                Checker = stamp.Checker
            };
            DrawGostFrameAndStamp(canvas, pageW_pt, pageH_pt, ptPerMm, probeStamp, plan.ActiveScale, plan.DensePageNumber, plan.Tiles.Count, true, "А4");
            pdf.EndPage();
            pdf.Close();
        }

        public int UpscaleDenseTiles(CadLayoutPlan plan)
        {
            int cur = plan.ActiveScale;
            int finerScale = cur > 1000 ? 1000 : (cur > 500 ? 500 : (cur > 250 ? 250 : (cur > 200 ? 200 : 100)));
            if (finerScale >= cur) return cur;

            var newTiles = new List<CadSheetTile>();
            double ratio = (double)finerScale / cur;

            foreach (var t in plan.Tiles)
            {
                double areaDm2 = Math.Max(1.0, (t.TileFormat.WidthMm * t.TileFormat.HeightMm) / 10000.0);
                if (t.TextCount / areaDm2 < 8.5)
                {
                    newTiles.Add(t);
                    continue;
                }

                int subCols = Math.Max(2, (int)Math.Ceiling(1.0 / ratio));
                int subRows = Math.Max(2, (int)Math.Ceiling(1.0 / ratio));
                double subW = (t.MaxX - t.MinX) / subCols;
                double subH = (t.MaxY - t.MinY) / subRows;

                for (int r = 0; r < subRows; r++)
                {
                    for (int c = 0; c < subCols; c++)
                    {
                        double sMinX = t.MinX + c * subW;
                        double sMaxX = sMinX + subW;
                        double sMaxY = t.MaxY - r * subH;
                        double sMinY = sMaxY - subH;

                        var b = GetContentBoundsInBox(plan.Document, sMinX, sMinY, sMaxX, sMaxY);
                        if (b.maxX <= b.minX || b.maxY <= b.minY) continue;

                        newTiles.Add(new CadSheetTile
                        {
                            Row = t.Row,
                            Col = t.Col,
                            MinX = sMinX,
                            MaxX = sMaxX,
                            MinY = sMinY,
                            MaxY = sMaxY,
                            TileFormat = t.TileFormat,
                            IsLandscape = t.IsLandscape,
                            EntityCount = t.EntityCount,
                            CustomScale = finerScale
                        });
                    }
                }
            }

            plan.Tiles = newTiles;
            for (int i = 0; i < plan.Tiles.Count; i++)
                plan.Tiles[i].PageNumber = i + 1;
            plan.HasDenseNodes = false;
            return finerScale;
        }


        public void ExportAlbumToPdf(CadLayoutPlan plan, CadGostStampInfo stamp, string pdfPath, Action<int, int>? onProgress = null)
        {
            float ptPerMm = 72.0f / 25.4f;
            int totalPages = plan.Tiles.Count;
            var suppressedTrees = ComputeTaxationSuppressedPoints(plan);

            using var fs = File.Create(pdfPath);
            using var pdf = SKDocument.CreatePdf(fs, new SKDocumentPdfMetadata
            {
                Title = LocalizationManager.T("DefaultObjectName"),
                RasterDpi = 300,
                EncodingQuality = 95
            });

            if (plan.Tiles.Count > 1)
            {
                float ovW = 420f * ptPerMm;
                float ovH = 297f * ptPerMm;
                var ovCanvas = pdf.BeginPage(ovW, ovH);
                ovCanvas.Clear(SKColors.White);

                byte[] ovPng = RenderOverviewWithGridPng(plan);
                using var ovBmp = SKBitmap.Decode(ovPng);
                if (ovBmp != null)
                {
                    float ovLeft = 20f * ptPerMm;
                    float ovTop = 5f * ptPerMm;
                    float ovRight = ovW - 5f * ptPerMm;
                    float ovBottom = ovH - 62f * ptPerMm;
                    float s = Math.Min((ovRight - ovLeft) / ovBmp.Width, (ovBottom - ovTop) / ovBmp.Height);
                    float dw = ovBmp.Width * s;
                    float dh = ovBmp.Height * s;
                    float dx = ovLeft + (ovRight - ovLeft - dw) * 0.5f;
                    float dy = ovTop + (ovBottom - ovTop - dh) * 0.5f;
                    ovCanvas.DrawBitmap(ovBmp, new SKRect(dx, dy, dx + dw, dy + dh));
                }

                string ovNotes = stamp.NotesText ?? "";
                if (plan.ManualQuestions != null && plan.ManualQuestions.Count > 0)
                {
                    string sheetWord = LocalizationManager.T("PdfSheetWord");
                    var qLines = plan.ManualQuestions
                        .Where(q => !string.IsNullOrWhiteSpace(q.Description))
                        .Select(q => $"?{q.Index} ({sheetWord} {(q.PageNumber > 0 ? q.PageNumber.ToString() : "-")}): {q.Description}");
                    if (qLines.Any())
                        ovNotes = (ovNotes + $"\n{LocalizationManager.T("PdfQuestionsPrefix")} " + string.Join("; ", qLines)).Trim();
                }

                var ovStamp = new CadGostStampInfo
                {
                    ProjectCode = stamp.ProjectCode,
                    ObjectName = $"{stamp.ObjectName} — {LocalizationManager.T("PdfOverviewSuffix")}",
                    Stage = stamp.Stage,
                    Organization = stamp.Organization,
                    Director = stamp.Director,
                    DirectorDate = stamp.DirectorDate,
                    DirectorSignPath = stamp.DirectorSignPath,
                    Approver = stamp.Approver,
                    ApproverDate = stamp.ApproverDate,
                    ApproverSignPath = stamp.ApproverSignPath,
                    Author = stamp.Author,
                    AuthorDate = stamp.AuthorDate,
                    AuthorSignPath = stamp.AuthorSignPath,
                    Gip = stamp.Gip,
                    GipDate = stamp.GipDate,
                    Checker = stamp.Checker,
                    CheckerDate = stamp.CheckerDate,
                    NotesText = ovNotes
                };

               
                DrawGostFrameAndStamp(ovCanvas, ovW, ovH, ptPerMm, ovStamp, 0, 0, totalPages, false, "А3", false);
                DrawLegendAndNotes(ovCanvas, 20f * ptPerMm, ovW - 5f * ptPerMm, ovH - 5f * ptPerMm, ptPerMm, ovStamp, 55f, 5f * ptPerMm);
                DrawDemoWatermark(ovCanvas, ovW, ovH, ptPerMm);
                pdf.EndPage();
            }

                       foreach (var tile in plan.Tiles)
            {
                if (!LicenseManager.IsActivated && tile.PageNumber > LicenseManager.DemoMaxPages)
                    break;

                onProgress?.Invoke(tile.PageNumber, totalPages);

       

                double paperW = tile.IsLandscape ? Math.Max(tile.TileFormat.WidthMm, tile.TileFormat.HeightMm)
                                                 : Math.Min(tile.TileFormat.WidthMm, tile.TileFormat.HeightMm);
                double paperH = tile.IsLandscape ? Math.Min(tile.TileFormat.WidthMm, tile.TileFormat.HeightMm)
                                                 : Math.Max(tile.TileFormat.WidthMm, tile.TileFormat.HeightMm);

                float pageW_pt = (float)(paperW * ptPerMm);
                float pageH_pt = (float)(paperH * ptPerMm);
                var canvas = pdf.BeginPage(pageW_pt, pageH_pt);
                canvas.Clear(SKColors.White);

                float leftMargin = 20f * ptPerMm;
                float margin5 = 5f * ptPerMm;
                float workW_pt = pageW_pt - leftMargin - margin5;

                bool useCompactStamp = tile.PageNumber > 1;
                float activeStampH_mm = useCompactStamp ? 15f : 55f;

                bool isWideBottom = (paperW - 25.0 - 185.0) >= 115.0;
                float bottomReserve_mm = isWideBottom
                    ? Math.Max(activeStampH_mm + 2f, 34f)
                    : Math.Max(activeStampH_mm + 6f, 32f);

                double worldW = Math.Max(1e-6, plan.WorldMaxX - plan.WorldMinX);
                double worldH = Math.Max(1e-6, plan.WorldMaxY - plan.WorldMinY);
                double ratio = worldW / worldH;
                float kmW_mm = Math.Clamp((float)(48f * Math.Sqrt(ratio)), 40f, 70f);
                float kmH_mm = Math.Clamp((float)(48f / Math.Sqrt(ratio)), 34f, 60f);
                if (kmW_mm + 190f > paperW - 25f) { kmW_mm = 36f; kmH_mm = 30f; }

                float stampTop = pageH_pt - margin5 - bottomReserve_mm * ptPerMm;
                var usableWorkRect = new SKRect(leftMargin, margin5, pageW_pt - margin5, stampTop);
                float usableH_pt = stampTop - margin5;

                canvas.Save();
                canvas.ClipRect(usableWorkRect);

                int tileScale = tile.CustomScale ?? plan.ActiveScale;
                bool hasCustomScale = tile.CustomScale.HasValue && tile.CustomScale.Value != plan.ActiveScale;
                double scaleX = workW_pt / Math.Max(1e-6, tile.MaxX - tile.MinX);
                double scaleY = usableH_pt / Math.Max(1e-6, tile.MaxY - tile.MinY);
                double scale = Math.Min(scaleX, scaleY);
                double drawW = (tile.MaxX - tile.MinX) * scale;
                double drawH = (tile.MaxY - tile.MinY) * scale;
                float offX = leftMargin + (float)((workW_pt - drawW) * 0.5);
                float offY = margin5 + (float)((usableH_pt - drawH) * 0.5);

                float ToPtX(double wx) => (float)(offX + (wx - tile.MinX) * scale);
                float ToPtY(double wy) => (float)(offY + drawH - (wy - tile.MinY) * scale);

                var northCenter = FindCleanestSpotForNorthArrow(
                    plan.Document, tile,
                    leftMargin, margin5, pageW_pt - margin5, stampTop, ptPerMm,
                    offX, offY, drawH, scale);

                var kmRect = FindCleanestCornerForKeyMap(
                    plan.Document, tile,
                    leftMargin, margin5, pageW_pt - margin5, stampTop,
                    kmW_mm * ptPerMm, kmH_mm * ptPerMm, ptPerMm, bottomReserve_mm,
                    offX, offY, drawH, scale, northCenter);

                DrawCadVectorGeometry(canvas, plan.Document, ToPtX, ToPtY, scale, suppressedTrees, plan.UnitToMm);
                DrawSmartDeconflictedTexts(canvas, plan.Document, ToPtX, ToPtY, scale, ptPerMm, usableWorkRect, plan.EnableAutoDeconflictLabels, plan.EnableTaxationGrouping, plan.UnitToMm, plan.TaxationRecords);

                CadDataAuditor.DrawAuditMarkers(canvas, plan.AuditIssues, ToPtX, ToPtY, ptPerMm * 0.35f);
                CadDataAuditor.DrawManualQuestionMarkers(canvas, plan.ManualQuestions, ToPtX, ToPtY, ptPerMm * 0.35f);
                canvas.Restore();

                DrawNorthArrow(canvas, northCenter.X, northCenter.Y, ptPerMm);
                DrawMatchLineLabels(canvas, plan, tile, leftMargin, margin5, pageW_pt - margin5, stampTop, pageH_pt - 1.5f * ptPerMm, ptPerMm, ToPtX, ToPtY);

                if (plan.Tiles.Count > 1 && plan.ShowMiniKeyMapOnSheets && kmRect.HasValue)
                    DrawMiniKeyMap(canvas, plan, tile, kmRect.Value.Left, kmRect.Value.Top, kmRect.Value.Width, kmRect.Value.Height, ptPerMm);

                var tileStamp = stamp;
                if (plan.ManualQuestions != null && plan.ManualQuestions.Count > 0)
                {
                    var sheetQuestions = plan.ManualQuestions
                        .Where(q => q.X >= tile.MinX && q.X <= tile.MaxX && q.Y >= tile.MinY && q.Y <= tile.MaxY && !string.IsNullOrWhiteSpace(q.Description))
                        .Select(q => $"?{q.Index}: {q.Description}")
                        .ToList();

                    if (sheetQuestions.Count > 0)
                    {
                        tileStamp = new CadGostStampInfo
                        {
                            ProjectCode = stamp.ProjectCode,
                            ObjectName = stamp.ObjectName,
                            DrawingTitle = stamp.DrawingTitle,
                            Stage = stamp.Stage,
                            Organization = stamp.Organization,
                            Director = stamp.Director,
                            DirectorDate = stamp.DirectorDate,
                            DirectorSignPath = stamp.DirectorSignPath,
                            Approver = stamp.Approver,
                            ApproverDate = stamp.ApproverDate,
                            ApproverSignPath = stamp.ApproverSignPath,
                            Author = stamp.Author,
                            AuthorDate = stamp.AuthorDate,
                            AuthorSignPath = stamp.AuthorSignPath,
                            Gip = stamp.Gip,
                            GipDate = stamp.GipDate,
                            Checker = stamp.Checker,
                            CheckerDate = stamp.CheckerDate,
                            NotesText = ((stamp.NotesText ?? "") + $"\n{LocalizationManager.T("PdfSheetQuestionsPrefix")} " + string.Join("; ", sheetQuestions)).Trim()
                        };
                    }
                }
                string shortFmt = tile.TileFormat.Name.Split(' ').FirstOrDefault() ?? "А3";
               
DrawGostFrameAndStamp(canvas, pageW_pt, pageH_pt, ptPerMm, tileStamp, tileScale, tile.PageNumber, totalPages, useCompactStamp, shortFmt, hasCustomScale);
DrawLegendAndNotes(canvas, leftMargin, pageW_pt - margin5, pageH_pt - margin5, ptPerMm, tileStamp, activeStampH_mm, margin5);
DrawDemoWatermark(canvas, pageW_pt, pageH_pt, ptPerMm);

pdf.EndPage();
            }

            pdf.Close();
        }




        private SKPoint FindCleanestSpotForNorthArrow(
      CadDocument doc, CadSheetTile tile,
      float left, float top, float right, float bottom, float mm,
      float offX, float offY, double drawH, double scale)
        {
            float r = 13f * mm;
            var candidates = new List<SKPoint>
    {
        new SKPoint(left + 26f * mm, top + 20f * mm),
        new SKPoint(right - 18f * mm, top + 20f * mm),
        new SKPoint((left + right) * 0.5f, top + 20f * mm),
        new SKPoint(right - 18f * mm, bottom - 20f * mm)
    };

            SKPoint bestPt = candidates.First();
            int minHits = int.MaxValue;

            foreach (var pt in candidates)
            {
                if (pt.X - r < left || pt.X + r > right || pt.Y - r < top || pt.Y + r > bottom) continue;

                double wMinX = tile.MinX + (pt.X - r - offX) / scale;
                double wMaxX = tile.MinX + (pt.X + r - offX) / scale;
                double wMaxY = tile.MinY + (offY + drawH - (pt.Y - r)) / scale;
                double wMinY = tile.MinY + (offY + drawH - (pt.Y + r)) / scale;

                int hits = CountEntitiesInBox(doc, wMinX, wMinY, wMaxX, wMaxY);
                if (hits < minHits)
                {
                    minHits = hits;
                    bestPt = pt;
                    if (hits == 0) break;
                }
            }
            return bestPt;
        }

        private SKRect? FindCleanestCornerForKeyMap(
    CadDocument doc, CadSheetTile tile,
    float left, float top, float right, float bottom,
    float keyW, float keyH, float mm, float activeStampH_mm,
    float offX, float offY, double drawH, double scale,
    SKPoint northArrowCenter)
        {
            float pad = 3f * mm;
            float stampTopY = bottom - (activeStampH_mm + 3f) * mm;
            var northBox = new SKRect(northArrowCenter.X - 15f * mm, northArrowCenter.Y - 18f * mm,
                                      northArrowCenter.X + 15f * mm, northArrowCenter.Y + 18f * mm);

            var candidates = new List<SKRect>();

            // Сетка 4x4 по рабочей области листа для поиска абсолютно пустой «прогалины»
            for (int row = 0; row < 4; row++)
            {
                float ry = top + pad + row * Math.Max(0f, (stampTopY - top - pad - keyH) / 3f);
                for (int col = 0; col < 4; col++)
                {
                    float rx = left + pad + col * Math.Max(0f, (right - left - pad * 2f - keyW) / 3f);
                    candidates.Add(new SKRect(rx, ry, rx + keyW, ry + keyH));
                }
            }

            SKRect? bestRect = null;
            int minHits = int.MaxValue;

            foreach (var rect in candidates)
            {
                if (rect.Top < top + pad || rect.Bottom > stampTopY) continue;
                if (rect.IntersectsWith(northBox)) continue;

                double wMinX = tile.MinX + (rect.Left - offX) / scale;
                double wMaxX = tile.MinX + (rect.Right - offX) / scale;
                double wMaxY = tile.MinY + (offY + drawH - rect.Top) / scale;
                double wMinY = tile.MinY + (offY + drawH - rect.Bottom) / scale;

                int hits = CountEntitiesInBox(doc, wMinX, wMinY, wMaxX, wMaxY);
                if (hits < minHits)
                {
                    minHits = hits;
                    bestRect = rect;
                    if (hits == 0) return bestRect; // Нашли абсолютно пустое место!
                }
            }

            

            // В эксклюзивном случае, когда весь лист забит ситуацией и у штампа нет места — не рисуем мини-карту вообще, чтобы не перекрывать чертёж
            return null;
        }

        private static string CleanCadMText(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Replace("\\P", " ").Replace("\\~", " ");
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\\U\+([0-9A-Fa-f]{4})", m =>
                ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\\[fFhHwWcCaAtTqQ][^;]*;", "");
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\\[LlOoKk]", "");
            s = s.Replace("{", "").Replace("}", "").Trim();
            return s;
        }
        private void DrawSmartDeconflictedTexts(
    SKCanvas canvas, CadDocument doc,
    Func<double, float> toX, Func<double, float> toY,
    double scale, float mm, SKRect clipArea, bool enableLeaders,
    bool enableTaxation = false, double unitToMm = 1000.0,
    Dictionary<int, TaxationRecord>? taxRecords = null)
        {
            var safeRect = new SKRect(clipArea.Left + 1.5f * mm, clipArea.Top + 1.5f * mm, clipArea.Right - 1.5f * mm, clipArea.Bottom - 1.5f * mm);
            var rawTexts = new List<(string text, double wx, double wy, float x, float y, float sizePt, float angle, SKColor color)>();
            var segments = new List<(float x1, float y1, float x2, float y2)>();

            foreach (var ent in doc.Entities)
            {
                if (ent is Line l && segments.Count < 4000)
                    segments.Add((toX(l.StartPoint.X), toY(l.StartPoint.Y), toX(l.EndPoint.X), toY(l.EndPoint.Y)));
                else if (ent is TextEntity txt && !string.IsNullOrWhiteSpace(txt.Value))
                {
                    float px = toX(txt.InsertPoint.X);
                    float py = toY(txt.InsertPoint.Y);
                    if (clipArea.Contains(px, py))
                    {
                        string clean = CleanCadMText(txt.Value);
                        if (!string.IsNullOrEmpty(clean))
                        {
                            float sz = Math.Clamp((float)(txt.Height * scale), 1.4f * mm, 5.5f * mm);
                            rawTexts.Add((clean, txt.InsertPoint.X, txt.InsertPoint.Y, px, py, sz, (float)(-txt.Rotation * 180.0 / Math.PI), GetEntityColor(ent, true)));
                        }
                    }
                }
                else if (ent is MText mtxt && !string.IsNullOrWhiteSpace(mtxt.Value))
                {
                    float px = toX(mtxt.InsertPoint.X);
                    float py = toY(mtxt.InsertPoint.Y);
                    if (clipArea.Contains(px, py))
                    {
                        string clean = CleanCadMText(mtxt.Value);
                        if (!string.IsNullOrEmpty(clean))
                        {
                            float sz = Math.Clamp((float)(mtxt.Height * scale), 1.4f * mm, 5.5f * mm);
                            float mAngle = (float)(-mtxt.Rotation * 180.0 / Math.PI);
                            rawTexts.Add((clean, mtxt.InsertPoint.X, mtxt.InsertPoint.Y, px, py, sz, mAngle, GetEntityColor(ent, true)));
                        }
                    }
                }
            }

            if ((enableTaxation || (taxRecords != null && taxRecords.Count > 0)) && rawTexts.Count > 1)
            {
                double pointRadiusWorld = (0.35 * 1000.0) / Math.Max(1.0, unitToMm);
                double speciesRadiusWorld = (1.0 * 1000.0) / Math.Max(1.0, unitToMm);

                var taxNodes = new List<(int idx, int num, string prefix, double wx, double wy, float x, float y, float sz, float ang, SKColor col, TaxationPlantType pType, string species)>();
                var nonTax = new List<(string text, double wx, double wy, float x, float y, float sizePt, float angle, SKColor color)>();

                for (int i = 0; i < rawTexts.Count; i++)
                {
                    var t = rawTexts.ElementAt(i);
                    var m = System.Text.RegularExpressions.Regex.Match(t.text.Trim(), @"^(№?\s*)(\d{1,6})$");
                    if (m.Success && int.TryParse(m.Groups.Values.ElementAt(2).Value, out int num))
                    {
                        SKColor col = t.color;
                        TaxationPlantType pType = TaxationPlantType.Tree;
                        string sp = "";
                        if (taxRecords != null && taxRecords.TryGetValue(num, out var rec))
                        {
                            pType = rec.Type;
                            sp = rec.Species;
                            col = TaxationTableParser.GetColor(pType);
                        }
                        taxNodes.Add((i, num, m.Groups.Values.ElementAt(1).Value, t.wx, t.wy, t.x, t.y, t.sizePt, t.angle, col, pType, sp));
                    }
                    else
                        nonTax.Add(t);
                }

                taxNodes.Sort((a, b) => a.num.CompareTo(b.num));
                var visited = new bool[taxNodes.Count];
                var mergedTax = new List<(string text, double wx, double wy, float x, float y, float sizePt, float angle, SKColor color)>();

                for (int i = 0; i < taxNodes.Count; i++)
                {
                    if (visited[i]) continue;
                    visited[i] = true;
                    var group = new List<int> { i };
                    var baseNode = taxNodes.ElementAt(i);
                    int lastNum = baseNode.num;

                    if (enableTaxation)
                    {
                        for (int j = i + 1; j < taxNodes.Count; j++)
                        {
                            if (visited[j]) continue;
                            var cand = taxNodes.ElementAt(j);

                            // В диапазон включаем только строго подряд идущие номера одной породы (без запятых)
                            if (cand.num != lastNum + 1) continue;
                            if (cand.pType != baseNode.pType) continue;
                            if (!string.IsNullOrEmpty(baseNode.species) || !string.IsNullOrEmpty(cand.species))
                            {
                                if (baseNode.species != cand.species) continue;
                            }

                            double dx = cand.wx - baseNode.wx;
                            double dy = cand.wy - baseNode.wy;
                            double maxR = !string.IsNullOrEmpty(baseNode.species) ? speciesRadiusWorld : pointRadiusWorld;

                            if (dx * dx + dy * dy <= maxR * maxR)
                            {
                                visited[j] = true;
                                group.Add(j);
                                lastNum = cand.num;
                            }
                        }
                    }

                

                group.Sort((a, b) => taxNodes.ElementAt(a).num.CompareTo(taxNodes.ElementAt(b).num));
                    var first = taxNodes.ElementAt(group.First());

                    if (group.Count == 1)
                    {
                        mergedTax.Add(($"{first.prefix}{first.num}", first.wx, first.wy, first.x, first.y, first.sz, first.ang, first.col));
                    }
                    else
                    {
                        var ranges = new List<string>();
                        int rStart = first.num;
                        int rPrev = rStart;

                        string FormatRange(int a, int b)
                        {
                            if (a == b) return a.ToString();
                            string sa = a.ToString();
                            string sb = b.ToString();
                            if (sa.Length == sb.Length && sa.Length >= 4 && sa[..^2] == sb[..^2])
                                return $"{sa}-{sb[^2..]}";
                            return $"{sa}-{sb}";
                        }

                        for (int k = 1; k < group.Count; k++)
                        {
                            int curNum = taxNodes.ElementAt(group.ElementAt(k)).num;
                            if (curNum <= rPrev + 1)
                                rPrev = curNum;
                            else
                            {
                                ranges.Add(FormatRange(rStart, rPrev));
                                rStart = rPrev = curNum;
                            }
                        }
                        ranges.Add(FormatRange(rStart, rPrev));

                        double avgWx = group.Average(idx => taxNodes.ElementAt(idx).wx);
                        double avgWy = group.Average(idx => taxNodes.ElementAt(idx).wy);
                        float avgX = group.Average(idx => taxNodes.ElementAt(idx).x);
                        float avgY = group.Average(idx => taxNodes.ElementAt(idx).y);
                        string label = $"{first.prefix}{string.Join(",", ranges)}";
                        mergedTax.Add((label, avgWx, avgWy, avgX, avgY, first.sz, 0f, first.col));
                    }
                }

                rawTexts = nonTax;
                rawTexts.AddRange(mergedTax);
            }

            float densityScale = rawTexts.Count > 250 ? 0.78f : (rawTexts.Count > 90 ? 0.85f : (rawTexts.Count > 35 ? 0.92f : 1.0f));
            float minFontSize = 1.55f * mm;
            float cellSize = Math.Max(8f, 12f * mm);
            var grid = new Dictionary<(int, int), List<SKRect>>();

            bool IsOccupied(SKRect box)
            {
                int gx0 = (int)Math.Floor(box.Left / cellSize);
                int gx1 = (int)Math.Floor(box.Right / cellSize);
                int gy0 = (int)Math.Floor(box.Top / cellSize);
                int gy1 = (int)Math.Floor(box.Bottom / cellSize);
                for (int gx = gx0; gx <= gx1; gx++)
                    for (int gy = gy0; gy <= gy1; gy++)
                        if (grid.TryGetValue((gx, gy), out var list))
                            for (int i = 0; i < list.Count; i++)
                                if (list.ElementAt(i).IntersectsWith(box)) return true;
                return false;
            }

            void AddOccupied(SKRect box)
            {
                int gx0 = (int)Math.Floor(box.Left / cellSize);
                int gx1 = (int)Math.Floor(box.Right / cellSize);
                int gy0 = (int)Math.Floor(box.Top / cellSize);
                int gy1 = (int)Math.Floor(box.Bottom / cellSize);
                for (int gx = gx0; gx <= gx1; gx++)
                    for (int gy = gy0; gy <= gy1; gy++)
                    {
                        if (!grid.TryGetValue((gx, gy), out var list))
                            grid[(gx, gy)] = list = new List<SKRect>(4);
                        list.Add(box);
                    }
            }
    

            using var paint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
            using var leaderPen = new SKPaint { Color = new SKColor(60, 60, 60), Style = SKPaintStyle.Stroke, StrokeWidth = 0.18f * mm, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 2.2f * mm);
            (float ux, float uy)[] dirs =
            {
        (0.75f, -0.75f), (-0.75f, -0.75f), (0.75f, 0.75f), (-0.75f, 0.75f),
        (1.0f, -0.45f), (-1.0f, -0.45f), (1.0f, 0.55f), (-1.0f, 0.55f)
    };

            foreach (var item in rawTexts)
            {
                float finalSize = Math.Max(minFontSize, item.sizePt * densityScale);
                font.Size = finalSize;
                float textW = font.MeasureText(item.text);
                float textH = finalSize * 0.85f;
                float angle = item.angle;
                if (enableLeaders && Math.Abs(angle) < 1f && segments.Count < 4000)
                {
                    foreach (var s in segments)
                    {
                        float mx = (s.x1 + s.x2) / 2f;
                        float my = (s.y1 + s.y2) / 2f;
                        if (Math.Abs(mx - item.x) < 4.5f * mm && Math.Abs(my - item.y) < 4.5f * mm)
                        {
                            double deg = Math.Atan2(s.y2 - s.y1, s.x2 - s.x1) * 180.0 / Math.PI;
                            while (deg > 85) deg -= 180;
                            while (deg < -85) deg += 180;
                            angle = (float)deg;
                            break;
                        }
                    }
                }
                float chosenX = item.x;
                float chosenY = item.y;
                if (enableLeaders)
                {
                    double rad = angle * Math.PI / 180.0;
                    float projW = (float)(Math.Abs(textW * Math.Cos(rad)) + Math.Abs(textH * Math.Sin(rad)));
                    float projH = (float)(Math.Abs(textW * Math.Sin(rad)) + Math.Abs(textH * Math.Cos(rad)));
                    float baseX = Math.Clamp(item.x, safeRect.Left + projH, Math.Max(safeRect.Left + projH, safeRect.Right - projW));
                    float baseY = Math.Clamp(item.y, safeRect.Top + projH, Math.Max(safeRect.Top + projH, safeRect.Bottom - projH));
                    chosenX = baseX;
                    chosenY = baseY;
                    bool placed = false;
                    var zeroBox = new SKRect(baseX, baseY - textH, baseX + textW, baseY);
                    if (safeRect.Contains(zeroBox) && !IsOccupied(zeroBox))
                    {
                        AddOccupied(zeroBox);
                        placed = true;
                    }
                    if (!placed)
                    {
                        float maxRadius = rawTexts.Count > 90 ? 12.0f * mm : 6.5f * mm;
                        for (float r = 1.4f * mm; r <= maxRadius && !placed; r += 1.4f * mm)
                        {
                            foreach (var (ux, uy) in dirs)
                            {
                                float cx = baseX + ux * r;
                                float cy = baseY + uy * r;
                                var box = new SKRect(cx, cy - textH, cx + textW, cy);
                                if (!safeRect.Contains(box)) continue;
                                if (!IsOccupied(box))
                                {
                                    chosenX = cx;
                                    chosenY = cy;
                                    AddOccupied(box);
                                    placed = true;
                                    break;
                                }
                            }
                        }
                    }
                    if (!placed)
                        AddOccupied(new SKRect(chosenX, chosenY - textH, chosenX + textW, chosenY));
                    float shiftDist = (float)Math.Sqrt((chosenX - item.x) * (chosenX - item.x) + (chosenY - item.y) * (chosenY - item.y));
                    if (shiftDist > 1.6f * mm)
                    {
                        float shelfY = chosenY + 0.4f * mm;
                        float elbowX = (chosenX + textW * 0.5f < item.x) ? (chosenX + textW) : chosenX;
                        paint.Color = new SKColor(60, 60, 60);
                        canvas.DrawCircle(item.x, item.y, 0.35f * mm, paint);
                        canvas.DrawLine(item.x, item.y, elbowX, shelfY, leaderPen);
                        canvas.DrawLine(chosenX, shelfY, chosenX + textW, shelfY, leaderPen);
                    }
                }
                paint.Color = item.color;
                canvas.Save();
                if (Math.Abs(angle) > 1f)
                    canvas.RotateDegrees(angle, chosenX, chosenY);
                canvas.DrawText(item.text, chosenX, chosenY, SKTextAlign.Left, font, paint);
                canvas.Restore();
            }
        }
        private void DrawNorthArrow(SKCanvas canvas, float cx, float cy, float mm)
        {
            float r = 10f * mm;
            using var pen = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = 0.4f * mm, IsAntialias = true };
            using var fill = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Fill, IsAntialias = true };
            using var font = new SKFont(LocalizationManager.GetPdfTypeface(true), 3.2f * mm);
            canvas.DrawCircle(cx, cy, r, pen);
            canvas.DrawLine(cx, cy - r - 2 * mm, cx, cy + r + 2 * mm, pen);
            canvas.DrawLine(cx - r * 0.6f, cy, cx + r * 0.6f, cy, pen);
            using var arrow = new SKPath();
            arrow.MoveTo(cx, cy - r - 2 * mm);
            arrow.LineTo(cx - 2 * mm, cy - r + 3 * mm);
            arrow.LineTo(cx + 2 * mm, cy - r + 3 * mm);
            arrow.Close();
            canvas.DrawPath(arrow, fill);
            canvas.DrawText(LocalizationManager.T("PdfNorth"), cx, cy - r - 3.5f * mm, SKTextAlign.Center, font, fill);
            canvas.DrawText(LocalizationManager.T("PdfSouth"), cx, cy + r + 5.5f * mm, SKTextAlign.Center, font, fill);
        }

        private void DrawMatchLineLabels(
    SKCanvas canvas, CadLayoutPlan plan, CadSheetTile tile,
    float left, float top, float right, float bottom, float outerBottomTextY, float mm,
    Func<double, float> toPtX, Func<double, float> toPtY)
        {
            using var dashPaint = new SKPaint
            {
                Color = new SKColor(220, 20, 130, 240),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 0.65f * mm,
                IsAntialias = true,
                PathEffect = SKPathEffect.CreateDash(new[] { 8f * mm, 2.5f * mm, 1.5f * mm, 2.5f * mm }, 0)
            };
            using var txtPaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var font = new SKFont(LocalizationManager.GetPdfTypeface(true), 2.5f * mm);

            string matchPrefix = LocalizationManager.T("PdfMatchLine");
            double tol = Math.Max(tile.MaxX - tile.MinX, tile.MaxY - tile.MinY) * 0.025;

            foreach (var other in plan.Tiles)
            {
                if (other == tile) continue;

                bool shareX = Math.Min(tile.MaxX, other.MaxX) - Math.Max(tile.MinX, other.MinX) > tol;
                bool shareY = Math.Min(tile.MaxY, other.MaxY) - Math.Max(tile.MinY, other.MinY) > tol;
                string matchText = $"{matchPrefix} {other.PageNumber}";

                if (shareX && Math.Abs(other.MinY - tile.MaxY) <= tol)
                {
                    canvas.DrawLine(left, top, right, top, dashPaint);
                    canvas.DrawText(matchText, (left + right) * 0.5f, top - 1.2f * mm, SKTextAlign.Center, font, txtPaint);
                }
                else if (shareX && other.MinY > tile.MinY + tol && other.MinY < tile.MaxY - tol)
                {
                    float yLine = toPtY(other.MinY);
                    canvas.DrawLine(left, yLine, right, yLine, dashPaint);
                    canvas.DrawText(matchText, (left + right) * 0.5f, top - 1.2f * mm, SKTextAlign.Center, font, txtPaint);
                }

                if (shareX && Math.Abs(other.MaxY - tile.MinY) <= tol)
                {
                    canvas.DrawLine(left, bottom, right, bottom, dashPaint);
                    canvas.DrawText(matchText, (left + right) * 0.45f, outerBottomTextY, SKTextAlign.Center, font, txtPaint);
                }
                else if (shareX && other.MaxY > tile.MinY + tol && other.MaxY < tile.MaxY - tol)
                {
                    float yLine = toPtY(other.MaxY);
                    canvas.DrawLine(left, yLine, right, yLine, dashPaint);
                    canvas.DrawText(matchText, (left + right) * 0.45f, outerBottomTextY, SKTextAlign.Center, font, txtPaint);
                }

                if (shareY && Math.Abs(other.MaxX - tile.MinX) <= tol)
                {
                    canvas.DrawLine(left, top, left, bottom, dashPaint);
                    canvas.Save();
                    canvas.RotateDegrees(-90, left - 1.2f * mm, (top + bottom) * 0.35f);
                    canvas.DrawText(matchText, left - 1.2f * mm, (top + bottom) * 0.35f, SKTextAlign.Center, font, txtPaint);
                    canvas.Restore();
                }
                else if (shareY && other.MaxX > tile.MinX + tol && other.MaxX < tile.MaxX - tol)
                {
                    float xLine = toPtX(other.MaxX);
                    canvas.DrawLine(xLine, top, xLine, bottom, dashPaint);
                    canvas.Save();
                    canvas.RotateDegrees(-90, left - 1.2f * mm, (top + bottom) * 0.35f);
                    canvas.DrawText(matchText, left - 1.2f * mm, (top + bottom) * 0.35f, SKTextAlign.Center, font, txtPaint);
                    canvas.Restore();
                }

                if (shareY && Math.Abs(other.MinX - tile.MaxX) <= tol)
                {
                    canvas.DrawLine(right, top, right, bottom, dashPaint);
                    canvas.Save();
                    canvas.RotateDegrees(-90, right + 3.2f * mm, (top + bottom) * 0.45f);
                    canvas.DrawText(matchText, right + 3.2f * mm, (top + bottom) * 0.45f, SKTextAlign.Center, font, txtPaint);
                    canvas.Restore();
                }
                else if (shareY && other.MinX > tile.MinX + tol && other.MinX < tile.MaxX - tol)
                {
                    float xLine = toPtX(other.MinX);
                    canvas.DrawLine(xLine, top, xLine, bottom, dashPaint);
                    canvas.Save();
                    canvas.RotateDegrees(-90, right + 3.2f * mm, (top + bottom) * 0.45f);
                    canvas.DrawText(matchText, right + 3.2f * mm, (top + bottom) * 0.45f, SKTextAlign.Center, font, txtPaint);
                    canvas.Restore();
                }
            }
        }

        private void DrawMiniKeyMap(SKCanvas canvas, CadLayoutPlan plan, CadSheetTile activeTile, float x, float y, float w, float h, float mm)
        {
            using var bg = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
            using var border = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = 0.45f * mm };
            using var tileStroke = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = 0.35f * mm };
            using var activeFill = new SKPaint { Color = new SKColor(220, 40, 40, 175), Style = SKPaintStyle.Fill };
            using var txtPaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var titleFont = new SKFont(LocalizationManager.GetPdfTypeface(true), 2.5f * mm);
            using var numFont = new SKFont(LocalizationManager.GetPdfTypeface(true), 2.4f * mm);

            canvas.DrawRect(x, y, w, h, bg);
            canvas.DrawRect(x, y, w, h, border);
            canvas.DrawText(LocalizationManager.T("PdfKeyMapTitle"), x + w / 2f, y + 3.6f * mm, SKTextAlign.Center, titleFont, txtPaint);

            float mapTop = y + 5.2f * mm;
            float mapH = h - 7.0f * mm;
            float mapW = w - 4.0f * mm;
            float mapLeft = x + 2.0f * mm;

            double allMinX = Math.Min(plan.WorldMinX, plan.Tiles.Min(t => t.MinX));
            double allMaxX = Math.Max(plan.WorldMaxX, plan.Tiles.Max(t => t.MaxX));
            double allMinY = Math.Min(plan.WorldMinY, plan.Tiles.Min(t => t.MinY));
            double allMaxY = Math.Max(plan.WorldMaxY, plan.Tiles.Max(t => t.MaxY));

            double sc = Math.Min(mapW / Math.Max(1e-6, allMaxX - allMinX),
                                 mapH / Math.Max(1e-6, allMaxY - allMinY));

            float gridW = (float)((allMaxX - allMinX) * sc);
            float gridH = (float)((allMaxY - allMinY) * sc);
            float offX = mapLeft + (mapW - gridW) * 0.5f;
            float offY = mapTop + (mapH - gridH) * 0.5f;

            foreach (var t in plan.Tiles)
            {
                float tx1 = (float)(offX + (t.MinX - allMinX) * sc);
                float ty1 = (float)(offY + gridH - (t.MaxY - allMinY) * sc);
                float tw = (float)((t.MaxX - t.MinX) * sc);
                float th = (float)((t.MaxY - t.MinY) * sc);

                if (t == activeTile)
                    canvas.DrawRect(tx1, ty1, tw, th, activeFill);
                canvas.DrawRect(tx1, ty1, tw, th, tileStroke);

                numFont.Size = Math.Clamp(Math.Min(tw, th) * 0.48f, 2.0f * mm, 3.4f * mm);
                canvas.DrawText(t.PageNumber.ToString(), tx1 + tw / 2f, ty1 + th / 2f + numFont.Size * 0.35f, SKTextAlign.Center, numFont, txtPaint);
            }
        }
        private HashSet<long> ComputeTaxationSuppressedPoints(CadLayoutPlan plan)
        {
            var suppressed = new HashSet<long>();
            if (!plan.EnableTaxationGrouping || plan.Document == null) return suppressed;

            double pointRadiusWorld = (0.35 * 1000.0) / Math.Max(1.0, plan.UnitToMm);
            double speciesRadiusWorld = (1.0 * 1000.0) / Math.Max(1.0, plan.UnitToMm);
            double maxSymbolDist = (1.2 * 1000.0) / Math.Max(1.0, plan.UnitToMm);
            double maxTreeCircleR = (0.8 * 1000.0) / Math.Max(1.0, plan.UnitToMm);
            double snapGrid = (0.25 * 1000.0) / Math.Max(1.0, plan.UnitToMm);
            long Key(double x, double y) => (((long)Math.Round(x / snapGrid)) << 32) ^ (uint)(long)Math.Round(y / snapGrid);

            // Собираем координаты всех условных знаков деревьев (малые кружки и блоки)
            var symbols = new List<(double x, double y)>();
            foreach (var ent in plan.Document.Entities)
            {
                if (ent is Circle c && c.Radius <= maxTreeCircleR)
                    symbols.Add((c.Center.X, c.Center.Y));
                else if (ent is Insert ins)
                    symbols.Add((ins.InsertPoint.X, ins.InsertPoint.Y));
            }

            (double x, double y)? FindNearestSymbol(double tx, double ty)
            {
                double bestD2 = maxSymbolDist * maxSymbolDist;
                (double x, double y)? best = null;
                foreach (var s in symbols)
                {
                    double d2 = (s.x - tx) * (s.x - tx) + (s.y - ty) * (s.y - ty);
                    if (d2 < bestD2)
                    {
                        bestD2 = d2;
                        best = s;
                    }
                }
                return best;
            }

            var taxNodes = new List<(int num, double wx, double wy, TaxationPlantType pType, string species)>();
            foreach (var ent in plan.Document.Entities)
            {
                string raw = ent is TextEntity t ? t.Value : (ent is MText mt ? mt.Value : "");
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string clean = CleanCadMText(raw);
                var m = System.Text.RegularExpressions.Regex.Match(clean.Trim(), @"^(№?\s*)(\d{1,6})$");
                if (!m.Success || !int.TryParse(m.Groups.Values.ElementAt(2).Value, out int num)) continue;

                double wx = ent is TextEntity te ? te.InsertPoint.X : ((MText)ent).InsertPoint.X;
                double wy = ent is TextEntity te2 ? te2.InsertPoint.Y : ((MText)ent).InsertPoint.Y;
                TaxationPlantType pType = TaxationPlantType.Tree;
                string sp = "";
                if (plan.TaxationRecords != null && plan.TaxationRecords.TryGetValue(num, out var rec))
                {
                    pType = rec.Type;
                    sp = rec.Species;
                }
                taxNodes.Add((num, wx, wy, pType, sp));
            }

            taxNodes.Sort((a, b) => a.num.CompareTo(b.num));
            var visited = new bool[taxNodes.Count];

            for (int i = 0; i < taxNodes.Count; i++)
            {
                if (visited[i]) continue;
                visited[i] = true;
                var group = new List<int> { i };
                var baseNode = taxNodes.ElementAt(i);
                int lastNum = baseNode.num;

                for (int j = i + 1; j < taxNodes.Count; j++)
                {
                    if (visited[j]) continue;
                    var cand = taxNodes.ElementAt(j);
                    // В диапазон включаем только строго подряд идущие номера одной породы
                    if (cand.num != lastNum + 1) continue;
                    if (cand.pType != baseNode.pType) continue;
                    if (!string.IsNullOrEmpty(baseNode.species) || !string.IsNullOrEmpty(cand.species))
                    {
                        if (baseNode.species != cand.species) continue;
                    }
                    double dx = cand.wx - baseNode.wx;
                    double dy = cand.wy - baseNode.wy;
                    double maxR = !string.IsNullOrEmpty(baseNode.species) ? speciesRadiusWorld : pointRadiusWorld;
                    if (dx * dx + dy * dy <= maxR * maxR)
                    {
                        visited[j] = true;
                        group.Add(j);
                        lastNum = cand.num;
                    }
                }

                if (group.Count > 1)
                {
                    var keptSym = FindNearestSymbol(baseNode.wx, baseNode.wy);
                    long keepKey = keptSym.HasValue ? Key(keptSym.Value.x, keptSym.Value.y) : Key(baseNode.wx, baseNode.wy);

                    for (int k = 1; k < group.Count; k++)
                    {
                        var absorbed = taxNodes.ElementAt(group.ElementAt(k));
                        var absSym = FindNearestSymbol(absorbed.wx, absorbed.wy);
                        if (absSym.HasValue)
                        {
                            long aKey = Key(absSym.Value.x, absSym.Value.y);
                            if (aKey != keepKey)
                                suppressed.Add(aKey);
                        }
                    }
                }
            }

            return suppressed;
        }


        private void DrawCadVectorGeometry(
            SKCanvas canvas, CadDocument doc, Func<double, float> toX, Func<double, float> toY, double scale,
            HashSet<long>? suppressedTreePoints = null, double unitToMm = 1000.0)
        {
            double snapGrid = (0.25 * 1000.0) / Math.Max(1.0, unitToMm);
            long Key(double x, double y) => (((long)Math.Round(x / snapGrid)) << 32) ^ (uint)(long)Math.Round(y / snapGrid);
            bool IsSuppressedSymbol(double wx, double wy) =>
                suppressedTreePoints != null && suppressedTreePoints.Count > 0 && suppressedTreePoints.Contains(Key(wx, wy));

            using var linePaint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 0.75f, IsAntialias = true };
            void RenderEntityList(IEnumerable<Entity> entities, double offX, double offY, double sx, double sy, double rotRad, SKColor? parentColor)
            {
                double cos = Math.Cos(rotRad);
                double sin = Math.Sin(rotRad);
                double Tx(double x, double y) => offX + (x * sx * cos - y * sy * sin);
                double Ty(double x, double y) => offY + (x * sx * sin + y * sy * cos);
                foreach (var ent in entities)
                {
                    var col = GetEntityColor(ent);
                    if (col == SKColors.Black && parentColor.HasValue) col = parentColor.Value;
                    linePaint.Color = col;
                    switch (ent)
                    {
                        case Line l:
                            canvas.DrawLine(
                                toX(Tx(l.StartPoint.X, l.StartPoint.Y)), toY(Ty(l.StartPoint.X, l.StartPoint.Y)),
                                toX(Tx(l.EndPoint.X, l.EndPoint.Y)), toY(Ty(l.EndPoint.X, l.EndPoint.Y)), linePaint);
                            break;
                        case LwPolyline lw when lw.Vertices.Count > 1:
                            using (var path = new SKPath())
                            {
                                var f = lw.Vertices.First();
                                path.MoveTo(toX(Tx(f.Location.X, f.Location.Y)), toY(Ty(f.Location.X, f.Location.Y)));
                                foreach (var v in lw.Vertices.Skip(1))
                                    path.LineTo(toX(Tx(v.Location.X, v.Location.Y)), toY(Ty(v.Location.X, v.Location.Y)));
                                if (lw.IsClosed) path.Close();
                                canvas.DrawPath(path, linePaint);
                            }
                            break;
                        case Polyline2D p2 when p2.Vertices.Count > 1:
                            using (var path = new SKPath())
                            {
                                var f = p2.Vertices.First();
                                path.MoveTo(toX(Tx(f.Location.X, f.Location.Y)), toY(Ty(f.Location.X, f.Location.Y)));
                                foreach (var v in p2.Vertices.Skip(1))
                                    path.LineTo(toX(Tx(v.Location.X, v.Location.Y)), toY(Ty(v.Location.X, v.Location.Y)));
                                if (p2.IsClosed) path.Close();
                                canvas.DrawPath(path, linePaint);
                            }
                            break;
                        case Circle c:
                            double cx = Tx(c.Center.X, c.Center.Y);
                            double cy = Ty(c.Center.X, c.Center.Y);
                            if (IsSuppressedSymbol(cx, cy)) break;
                            canvas.DrawCircle(
                                toX(cx), toY(cy),
                                (float)(c.Radius * Math.Abs(sx) * scale), linePaint);
                            break;
                        case Insert ins when ins.Block != null:
                            double ix = Tx(ins.InsertPoint.X, ins.InsertPoint.Y);
                            double iy = Ty(ins.InsertPoint.X, ins.InsertPoint.Y);
                            if (IsSuppressedSymbol(ix, iy)) break;
                            RenderEntityList(
                                ins.Block.Entities,
                                ix, iy,
                                sx * ins.XScale, sy * ins.YScale,
                                rotRad + ins.Rotation, col);
                            break;
                    }
                }
            }
            RenderEntityList(doc.Entities, 0, 0, 1.0, 1.0, 0.0, null);
        }
    
    




        private void DrawLegendAndNotes(SKCanvas canvas, float left, float right, float bottom, float mm, CadGostStampInfo stamp, float activeStampH_mm, float top = 0f)
        {
            float stampLeft = right - 185f * mm;
            float leftSpaceW = stampLeft - left;
            bool isWideBottom = leftSpaceW >= 115f * mm;

            using var titleFont = new SKFont(LocalizationManager.GetPdfTypeface(true), 2.5f * mm);
            using var textFont = new SKFont(LocalizationManager.GetPdfTypeface(false), 2.05f * mm);
            using var textBlack = new SKPaint { Color = SKColors.Black, IsAntialias = true };

            var items = new (string label, SKColor col, bool dashed)[]
            {
        (LocalizationManager.T("PdfLegPower"), new SKColor(210, 25, 25), false),
        (LocalizationManager.T("PdfLegComm"), new SKColor(15, 135, 40), true),
        (LocalizationManager.T("PdfLegHeat"), new SKColor(195, 145, 0), false),
        (LocalizationManager.T("PdfLegStorm"), new SKColor(0, 130, 165), false),
        (LocalizationManager.T("PdfLegSewer"), new SKColor(150, 80, 20), false),
        (LocalizationManager.T("PdfLegWater"), new SKColor(20, 65, 210), false)
            };

            float lineStep = 4.1f * mm;
            bool legendFitsBesideStamp = leftSpaceW >= 54f * mm;
            float legBlockBottom = (isWideBottom || legendFitsBesideStamp) ? bottom : (bottom - (activeStampH_mm + 1.5f) * mm);
            float legX = isWideBottom
                ? (stampLeft - 62f * mm)
                : (legendFitsBesideStamp ? (left + 3f * mm) : (right - 60f * mm));

            float curY = legBlockBottom - items.Length * lineStep - 1.5f * mm;
            canvas.DrawText(LocalizationManager.T("PdfLegendTitle"), legX, curY - 3.6f * mm, SKTextAlign.Left, titleFont, textBlack);

            foreach (var it in items)
            {
                using var linePaint = new SKPaint
                {
                    Color = it.col,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 0.55f * mm,
                    IsAntialias = true
                };
                if (it.dashed)
                    linePaint.PathEffect = SKPathEffect.CreateDash(new[] { 3.5f * mm, 1.5f * mm }, 0);

                canvas.DrawLine(legX, curY - 0.7f * mm, legX + 12f * mm, curY - 0.7f * mm, linePaint);
                canvas.DrawText(it.label, legX + 14.5f * mm, curY, SKTextAlign.Left, textFont, textBlack);
                curY += lineStep;
            }

            if (string.IsNullOrWhiteSpace(stamp.NotesText)) return;

            if (isWideBottom)
            {
                float noteX = left + 4f * mm;
                float maxNoteW = Math.Max(45f * mm, legX - noteX - 5f * mm);
                var wrappedLines = new List<string>();
                foreach (var rawLine in stamp.NotesText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string cur = "";
                    foreach (var word in rawLine.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        string test = string.IsNullOrEmpty(cur) ? word : $"{cur} {word}";
                        if (textFont.MeasureText(test) > maxNoteW && !string.IsNullOrEmpty(cur))
                        {
                            wrappedLines.Add(cur);
                            cur = "   " + word;
                        }
                        else
                            cur = test;
                    }
                    if (!string.IsNullOrEmpty(cur))
                        wrappedLines.Add(cur);
                }

                float noteStep = 3.3f * mm;
                float noteY = bottom - wrappedLines.Count * noteStep - 2.0f * mm;
                canvas.DrawText(LocalizationManager.T("PdfNotesTitle"), noteX, noteY - 3.6f * mm, SKTextAlign.Left, titleFont, textBlack);

                foreach (var ln in wrappedLines)
                {
                    canvas.DrawText(ln, noteX, noteY, SKTextAlign.Left, textFont, textBlack);
                    noteY += noteStep;
                }
            }
            else
            {
                // На узких книжных листах выносим Примечания НАРУЖУ за левую чёрную рамку (в поле 20 мм, выше графы "Инв. № подл.")
                float baseAnchorY = bottom - 152f * mm;
                float maxSideLen = Math.Max(70f * mm, baseAnchorY - Math.Max(top, 5f * mm) - 6f * mm);
                if (maxSideLen < 45f * mm)
                {
                    baseAnchorY = bottom - 34f * mm;
                    maxSideLen = Math.Max(90f * mm, baseAnchorY - Math.Max(top, 5f * mm) - 6f * mm);
                }

                var sideLines = new List<string>();
                foreach (var rawLine in stamp.NotesText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string cur = "";
                    foreach (var word in rawLine.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        string test = string.IsNullOrEmpty(cur) ? word : $"{cur} {word}";
                        if (textFont.MeasureText(test) > maxSideLen && !string.IsNullOrEmpty(cur))
                        {
                            sideLines.Add(cur);
                            cur = "   " + word;
                        }
                        else
                            cur = test;
                    }
                    if (!string.IsNullOrEmpty(cur))
                        sideLines.Add(cur);
                }

                float sideStep = 3.0f * mm;
                float totalBlockW = (sideLines.Count + 1) * sideStep;
                float baseAnchorX = left - Math.Min(16.5f * mm, totalBlockW + 2.0f * mm);

                canvas.Save();
                canvas.RotateDegrees(-90, baseAnchorX, baseAnchorY);
                canvas.DrawText(LocalizationManager.T("PdfNotesTitle"), baseAnchorX, baseAnchorY, SKTextAlign.Left, titleFont, textBlack);
                float offsetY = sideStep;
                foreach (var ln in sideLines)
                {
                    canvas.DrawText(ln, baseAnchorX, baseAnchorY + offsetY, SKTextAlign.Left, textFont, textBlack);
                    offsetY += sideStep;
                }
                canvas.Restore();
            }
        }

        private void DrawGostFrameAndStamp(SKCanvas canvas, float pageW, float pageH, float mm, CadGostStampInfo stamp, int scaleVal, int pageNum, int totalPages, bool compact = false, string formatLabel = "А3", bool showScaleOnCompact = false)
        {
            float left = 20f * mm;
            float top = 5f * mm;
            float right = pageW - 5f * mm;
            float bottom = pageH - 5f * mm;
            using var thickPen = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = 0.6f * mm };
            using var thinPen = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = 0.25f * mm };
            using var whiteFill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
            using var textBlack = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var fontSmall = new SKFont(LocalizationManager.GetPdfTypeface(false), 2.2f * mm);
            using var fontMed = new SKFont(LocalizationManager.GetPdfTypeface(false), 2.7f * mm);
            using var fontBold = new SKFont(LocalizationManager.GetPdfTypeface(true), 3.3f * mm);
            using var fontLogo = new SKFont(LocalizationManager.GetPdfTypeface(true), 3.8f * mm);

            canvas.DrawRect(left, top, right - left, bottom - top, thickPen);

            string cleanFmt = (formatLabel ?? "").Split('(').First().Trim();
            if (string.IsNullOrWhiteSpace(cleanFmt))
            {
                float minSide = Math.Min(pageW, pageH) / mm;
                float maxSide = Math.Max(pageW, pageH) / mm;
                if (Math.Abs(minSide - 210f) < 5f && Math.Abs(maxSide - 297f) < 5f)
                    cleanFmt = "А4";
                else if (Math.Abs(minSide - 297f) < 5f && Math.Abs(maxSide - 420f) < 5f)
                    cleanFmt = "А3";
                else if (Math.Abs(minSide - 297f) < 5f)
                {
                    int mult = (int)Math.Round(maxSide / 210f);
                    cleanFmt = mult > 1 ? $"А4×{mult}" : "А4";
                }
                else
                    cleanFmt = $"{Math.Round(minSide)}×{Math.Round(maxSide)}";
            }
            canvas.DrawText($"{LocalizationManager.T("PdfFormatWord")} {cleanFmt}", right, bottom + 3.5f * mm, SKTextAlign.Right, fontSmall, textBlack);

            float sideW = 12f * mm;
            float sideH = Math.Min(145f * mm, bottom - top - 5f * mm);
            float sideX = left - sideW;
            float sideY = bottom - sideH;
            canvas.DrawRect(sideX, sideY, sideW, sideH, thickPen);
            canvas.DrawLine(sideX + 5f * mm, sideY, sideX + 5f * mm, bottom, thinPen);
            canvas.DrawLine(sideX, sideY + 35f * mm, left, sideY + 35f * mm, thinPen);
            canvas.DrawLine(sideX, sideY + 60f * mm, left, sideY + 60f * mm, thinPen);
            canvas.DrawLine(sideX, sideY + 85f * mm, left, sideY + 85f * mm, thinPen);
            canvas.DrawLine(sideX, sideY + 110f * mm, left, sideY + 110f * mm, thinPen);
            void DrawSideTxt(string s, float yPos)
            {
                canvas.Save();
                canvas.RotateDegrees(-90, sideX + 3.8f * mm, yPos);
                canvas.DrawText(s, sideX + 3.8f * mm, yPos, SKTextAlign.Center, fontSmall, textBlack);
                canvas.Restore();
            }
            DrawSideTxt(LocalizationManager.T("PdfSideInvRepl"), sideY + 17.5f * mm);
            DrawSideTxt(LocalizationManager.T("PdfSideSignDate"), sideY + 47.5f * mm);
            DrawSideTxt(LocalizationManager.T("PdfSideInvOrig"), sideY + 127.5f * mm);

            void DrawTxt(string s, float x, float y, SKFont f, SKTextAlign align = SKTextAlign.Left)
            {
                if (!string.IsNullOrWhiteSpace(s))
                    canvas.DrawText(s, x, y, align, f, textBlack);
            }
            void DrawSignaturePng(string? pngPath, float cellX, float rowBottomY)
            {
                if (string.IsNullOrWhiteSpace(pngPath) || !File.Exists(pngPath)) return;
                try
                {
                    using var stream = File.OpenRead(pngPath);
                    using var bmp = SKBitmap.Decode(stream);
                    if (bmp == null) return;
                    using var img = SKImage.FromBitmap(bmp);
                    var sampling = new SKSamplingOptions(SKFilterMode.Linear);
                    var dst = new SKRect(cellX + 0.5f * mm, rowBottomY - 5.8f * mm, cellX + 14.5f * mm, rowBottomY + 0.4f * mm);
                    canvas.DrawImage(img, dst, sampling, textBlack);
                }
                catch { }
            }

            float stampW = Math.Min(185f * mm, right - left);
            float sx = right - stampW;
            if (compact)
            {
                float stampH = 15f * mm;
                float sy = bottom - stampH;
                canvas.DrawRect(sx, sy, stampW, stampH, whiteFill);
                canvas.DrawRect(sx, sy, stampW, stampH, thickPen);
                float c1 = sx + 65f * mm;
                float c2 = right - 20f * mm;
                canvas.DrawLine(c1, sy, c1, bottom, thickPen);
                canvas.DrawLine(c2, sy, c2, bottom, thickPen);
                float[] wCols = { 7f, 10f, 10f, 13f, 15f };
                float curX = sx;
                foreach (float w in wCols)
                {
                    curX += w * mm;
                    canvas.DrawLine(curX, sy, curX, bottom, thinPen);
                }
                canvas.DrawLine(sx, sy + 5f * mm, c1, sy + 5f * mm, thinPen);
                canvas.DrawLine(sx, sy + 10f * mm, c1, sy + 10f * mm, thinPen);
                canvas.DrawLine(c2, sy + 7.5f * mm, right, sy + 7.5f * mm, thinPen);
                DrawTxt(LocalizationManager.T("PdfColChg"), sx + 1f * mm, sy + 13.7f * mm, fontSmall);
                DrawTxt(LocalizationManager.T("PdfColQty"), sx + 7.5f * mm, sy + 13.7f * mm, fontSmall);
                DrawTxt(LocalizationManager.T("PdfColSheet"), sx + 18f * mm, sy + 13.7f * mm, fontSmall);
                DrawTxt(LocalizationManager.T("PdfColDoc"), sx + 28f * mm, sy + 13.7f * mm, fontSmall);
                DrawTxt(LocalizationManager.T("PdfColSign"), sx + 41f * mm, sy + 13.7f * mm, fontSmall);
                DrawTxt(LocalizationManager.T("PdfColDate"), sx + 56f * mm, sy + 13.7f * mm, fontSmall);
                DrawTxt(stamp.ProjectCode, c1 + 35f * mm, sy + 9.2f * mm, fontBold, SKTextAlign.Center);
                DrawTxt(LocalizationManager.T("PdfSheetWord"), c2 + 10f * mm, sy + 5.2f * mm, fontSmall, SKTextAlign.Center);
                DrawTxt(pageNum > 0 ? $"{pageNum}" : "", c2 + 10f * mm, sy + 12.8f * mm, fontBold, SKTextAlign.Center);

                // Если лист укрупнён до индивидуального масштаба (например, 1:250 при основном 1:500) — чётко указываем масштаб над малым штампом
                if (showScaleOnCompact && scaleVal > 0)
                    DrawTxt($"{LocalizationManager.T("PdfScaleWord")} 1:{scaleVal}", right - 2f * mm, sy - 1.5f * mm, fontBold, SKTextAlign.Right);
                return;
            }

            float fullH = 55f * mm;
            float fsy = bottom - fullH;
            canvas.DrawRect(sx, fsy, stampW, fullH, whiteFill);
            canvas.DrawRect(sx, fsy, stampW, fullH, thickPen);
            float col65 = sx + 65f * mm;
            float col135 = sx + 135f * mm;
            canvas.DrawLine(col65, fsy, col65, bottom, thickPen);
            canvas.DrawLine(col135, fsy + 15f * mm, col135, bottom, thickPen);
            canvas.DrawLine(col65, fsy + 15f * mm, right, fsy + 15f * mm, thickPen);
            canvas.DrawLine(col65, fsy + 35f * mm, right, fsy + 35f * mm, thickPen);
            for (int i = 1; i <= 10; i++)
                canvas.DrawLine(sx, fsy + i * 5f * mm, col65, fsy + i * 5f * mm, thinPen);

            float[] leftCols = { 7f, 10f, 10f, 13f, 15f };
            float lx = sx;
            for (int i = 0; i < leftCols.Length; i++)
            {
                lx += leftCols[i] * mm;
                if (i == 0 || i == 2)
                    canvas.DrawLine(lx, fsy, lx, fsy + 30f * mm, thinPen);
                else
                    canvas.DrawLine(lx, fsy, lx, bottom, thinPen);
            }
            float signColX = sx + 40f * mm;
            float dateColX = sx + 55.8f * mm;

            DrawTxt(LocalizationManager.T("PdfColChg"), sx + 1f * mm, fsy + 28.7f * mm, fontSmall);
            DrawTxt(LocalizationManager.T("PdfColQty"), sx + 7.5f * mm, fsy + 28.7f * mm, fontSmall);
            DrawTxt(LocalizationManager.T("PdfColSheet"), sx + 18f * mm, fsy + 28.7f * mm, fontSmall);
            DrawTxt(LocalizationManager.T("PdfColDoc"), sx + 28f * mm, fsy + 28.7f * mm, fontSmall);
            DrawTxt(LocalizationManager.T("PdfColSign"), sx + 41f * mm, fsy + 28.7f * mm, fontSmall);
            DrawTxt(LocalizationManager.T("PdfColDate"), sx + 56f * mm, fsy + 28.7f * mm, fontSmall);

            DrawTxt(LocalizationManager.T("PdfRoleDirector"), sx + 0.8f * mm, fsy + 33.7f * mm, fontSmall);
            DrawTxt(stamp.Director, sx + 17.8f * mm, fsy + 33.7f * mm, fontSmall);
            DrawTxt(stamp.DirectorDate, dateColX, fsy + 33.7f * mm, fontSmall);
            DrawSignaturePng(stamp.DirectorSignPath, signColX, fsy + 35f * mm);

            DrawTxt(LocalizationManager.T("PdfRoleApprover"), sx + 0.8f * mm, fsy + 38.7f * mm, fontSmall);
            DrawTxt(stamp.Approver, sx + 17.8f * mm, fsy + 38.7f * mm, fontSmall);
            DrawTxt(stamp.ApproverDate, dateColX, fsy + 38.7f * mm, fontSmall);
            DrawSignaturePng(stamp.ApproverSignPath, signColX, fsy + 40f * mm);

            DrawTxt(LocalizationManager.T("PdfRoleAuthor"), sx + 0.8f * mm, fsy + 43.7f * mm, fontSmall);
            DrawTxt(stamp.Author, sx + 17.8f * mm, fsy + 43.7f * mm, fontSmall);
            DrawTxt(stamp.AuthorDate, dateColX, fsy + 43.7f * mm, fontSmall);
            DrawSignaturePng(stamp.AuthorSignPath, signColX, fsy + 45f * mm);

            DrawTxt(LocalizationManager.T("PdfRoleGip"), sx + 0.8f * mm, fsy + 48.7f * mm, fontSmall);
            DrawTxt(stamp.Gip, sx + 17.8f * mm, fsy + 48.7f * mm, fontSmall);
            DrawTxt(stamp.GipDate, dateColX, fsy + 48.7f * mm, fontSmall);

            DrawTxt(LocalizationManager.T("PdfRoleChecker"), sx + 0.8f * mm, fsy + 53.7f * mm, fontSmall);
            DrawTxt(stamp.Checker, sx + 17.8f * mm, fsy + 53.7f * mm, fontSmall);
            DrawTxt(stamp.CheckerDate, dateColX, fsy + 53.7f * mm, fontSmall);

            float centerX = col65 + 35f * mm;
            DrawTxt(stamp.ProjectCode, centerX, fsy + 9.5f * mm, fontBold, SKTextAlign.Center);
            if (!string.IsNullOrWhiteSpace(stamp.ObjectName) && fontMed.MeasureText(stamp.ObjectName) > 66f * mm)
            {
                int mid = stamp.ObjectName.Length / 2;
                int splitIdx = stamp.ObjectName.LastIndexOf(' ', Math.Min(stamp.ObjectName.Length - 1, mid + 8));
                if (splitIdx <= 5) splitIdx = mid;
                string line1 = stamp.ObjectName[..splitIdx].Trim();
                string line2 = stamp.ObjectName[splitIdx..].Trim();
                DrawTxt(line1, centerX, fsy + 23.0f * mm, fontSmall, SKTextAlign.Center);
                DrawTxt(line2, centerX, fsy + 27.5f * mm, fontSmall, SKTextAlign.Center);
            }
            else
            {
                DrawTxt(stamp.ObjectName, centerX, fsy + 25.5f * mm, fontMed, SKTextAlign.Center);
            }

           
            if (!string.IsNullOrWhiteSpace(stamp.DrawingTitle))
            {
                DrawTxt(stamp.DrawingTitle, centerX, fsy + 43.0f * mm, fontMed, SKTextAlign.Center);
                if (scaleVal > 0)
                    DrawTxt($"{LocalizationManager.T("PdfScaleWord")} 1:{scaleVal}", centerX, fsy + 49.5f * mm, fontMed, SKTextAlign.Center);
            }
            else if (scaleVal > 0)
            {
                DrawTxt($"{LocalizationManager.T("PdfScaleWord")} 1:{scaleVal}", centerX, fsy + 46.5f * mm, fontMed, SKTextAlign.Center);
            }
            float cStage = col135;
            float cList = col135 + 15f * mm;
            float cTotal = col135 + 32f * mm;
            canvas.DrawLine(cList, fsy + 15f * mm, cList, fsy + 35f * mm, thinPen);
            canvas.DrawLine(cTotal, fsy + 15f * mm, cTotal, fsy + 35f * mm, thinPen);
            canvas.DrawLine(col135, fsy + 20f * mm, right, fsy + 20f * mm, thinPen);
            DrawTxt(LocalizationManager.T("PdfStageWord"), cStage + 7.5f * mm, fsy + 18.7f * mm, fontSmall, SKTextAlign.Center);
            DrawTxt(stamp.Stage, cStage + 7.5f * mm, fsy + 29.5f * mm, fontBold, SKTextAlign.Center);
            DrawTxt(LocalizationManager.T("PdfSheetWord"), cList + 8.5f * mm, fsy + 18.7f * mm, fontSmall, SKTextAlign.Center);
            DrawTxt(pageNum > 0 ? $"{pageNum}" : "", cList + 8.5f * mm, fsy + 29.5f * mm, fontBold, SKTextAlign.Center);
            DrawTxt(LocalizationManager.T("PdfSheetsWord"), cTotal + 9f * mm, fsy + 18.7f * mm, fontSmall, SKTextAlign.Center);
            DrawTxt(totalPages > 0 ? $"{totalPages}" : "", cTotal + 9f * mm, fsy + 29.5f * mm, fontBold, SKTextAlign.Center);
            string orgUpper = (stamp.Organization ?? "").Trim();
            if (orgUpper.Contains("Интеркарто", StringComparison.OrdinalIgnoreCase))
            {
                DrawTxt("ИНТЕРКАРТО", col135 + 21f * mm, fsy + 47.0f * mm, fontLogo, SKTextAlign.Center);
                float iconX = right - 9.5f * mm;
                float iconY = fsy + 39.5f * mm;
                float iconS = 7.5f * mm;
                using var goldPen = new SKPaint { Color = new SKColor(175, 130, 55), Style = SKPaintStyle.Stroke, StrokeWidth = 0.7f * mm };
                using var darkPen = new SKPaint { Color = new SKColor(45, 45, 45), Style = SKPaintStyle.Stroke, StrokeWidth = 0.7f * mm };
                canvas.DrawRect(iconX, iconY, iconS, iconS, goldPen);
                canvas.DrawLine(iconX + iconS * 0.35f, iconY, iconX + iconS * 0.35f, iconY + iconS * 0.65f, darkPen);
                canvas.DrawLine(iconX + iconS * 0.35f, iconY + iconS * 0.65f, iconX + iconS, iconY + iconS * 0.65f, darkPen);
            }
            else
            {
                DrawTxt(orgUpper, col135 + 25f * mm, fsy + 47.0f * mm, fontBold, SKTextAlign.Center);
            }
        }

        private static SKColor GetEntityColor(Entity ent, bool isText = false)
        {
            var col = (ent.Color.IsByLayer && ent.Layer != null) ? ent.Layer.Color : ent.Color;
            if (col.IsTrueColor || col.TrueColor > 0)
            {
                byte b = (byte)((col.TrueColor >> 16) & 0xFF);
                byte g = (byte)((col.TrueColor >> 8) & 0xFF);
                byte r = (byte)(col.TrueColor & 0xFF);
                if (r > 245 && g > 245 && b > 245)
                    return SKColors.Black;
                if (r > 200 && g > 180 && b < 90)
                    return new SKColor(165, 110, 0);
                return new SKColor(r, g, b);
            }
            short idx = col.Index;
            if (idx <= 0 && ent.Layer != null) idx = ent.Layer.Color.Index;
            if (idx == 1 || (idx >= 10 && idx <= 29)) return new SKColor(210, 25, 25);
            if (idx == 2 || (idx >= 40 && idx <= 59))
                return new SKColor(165, 110, 0);
            if (idx == 3 || (idx >= 60 && idx <= 119)) return new SKColor(15, 135, 40);
            if (idx == 4 || (idx >= 120 && idx <= 149)) return new SKColor(0, 130, 165);
            if (idx == 5 || (idx >= 150 && idx <= 189)) return new SKColor(20, 65, 210);
            if (idx == 6 || (idx >= 190 && idx <= 239)) return new SKColor(170, 25, 170);
            if (idx >= 30 && idx <= 39) return new SKColor(150, 80, 20);
            if (idx == 8 || idx == 9 || idx >= 250)
                return isText ? new SKColor(40, 40, 40) : new SKColor(105, 105, 105);
            return SKColors.Black;
        }
private void DrawDemoWatermark(SKCanvas canvas, float pageW_pt, float pageH_pt, float ptPerMm)
{
    if (LicenseManager.IsActivated) return;

    using var tf = LocalizationManager.GetPdfTypeface(true);
    using var font = new SKFont(tf, 18f * ptPerMm);
    using var paint = new SKPaint
    {
        Color = new SKColor(210, 30, 30, 52),
        IsAntialias = true
    };

    canvas.Save();
    canvas.Translate(pageW_pt * 0.5f, pageH_pt * 0.5f);
    canvas.RotateDegrees(-32f);

    string wm1 = "ДЕМО-ВЕРСИЯ • SCANMERGE CAD";
    string wm2 = "DEMO VERSION — ДЛЯ ОЗНАКОМЛЕНИЯ";
    float stepY = 68f * ptPerMm;
    float diag = (float)Math.Sqrt(pageW_pt * pageW_pt + pageH_pt * pageH_pt);

    for (float y = -diag * 0.5f; y <= diag * 0.5f; y += stepY)
    {
        canvas.DrawText(wm1, 0, y, SKTextAlign.Center, font, paint);
        canvas.DrawText(wm2, 0, y + 22f * ptPerMm, SKTextAlign.Center, font, paint);
    }

    canvas.Restore();
}

    }
}