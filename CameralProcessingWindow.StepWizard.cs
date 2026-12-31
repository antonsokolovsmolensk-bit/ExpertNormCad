using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private int _wizardCurrentStage = 0; // 0 = не запущен, 1 = Дороги + дуги, 2 = Тротуары + Дома/Заборы, 3 = Сети, 4 = Рельеф/Откосы
        private Button? _btnWizardNext;

        private void InitStepByStepWizard()
        {
            _btnWizardNext = BtnCamWizardNext;
            if (_btnWizardNext != null)
                _btnWizardNext.Content = "▶ Мастер: этап 1 — здания";
            if (TxtWizardStageStatus != null)
                TxtWizardStageStatus.Text = "Готов к этапу 1: здания";
        }

        private void BtnCamWizardNext_Click(object sender, RoutedEventArgs e)
        {
            if (CameralVisionEngine.SurveyPoints.Count == 0)
                CameralVisionEngine.ExtractPointsFromProject(_project);

            if (CameralVisionEngine.SurveyPoints.Count < 2)
            {
                MessageBox.Show("На чертеже не найдено полевых пикетов для пошаговой сборки.", "Мастер оцифровки");
                return;
            }

            if (_wizardCurrentStage >= 1 && _wizardCurrentStage < 4)
            {
                var res = MessageBox.Show(
                    $"Текущий этап №{_wizardCurrentStage} выполнен.\n\n" +
                    "• «Да» — утвердить и перейти к следующему этапу.\n" +
                    "• «Нет» — пересчитать текущий этап заново (после ручной правки карандашом).\n" +
                    "• «Отмена» — оставить как есть.",
                    "Мастер пошаговой оцифровки",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);

                if (res == MessageBoxResult.Cancel) return;
                if (res == MessageBoxResult.Yes) _wizardCurrentStage++;
            }
            else
            {
                _wizardCurrentStage = _wizardCurrentStage >= 4 ? 1 : _wizardCurrentStage + 1;
            }

            RunWizardStage(_wizardCurrentStage);
        }

        private void RunWizardStage(int stage)
        {
            string stageName = stage switch
            {
                1 => "Здания и сооружения",
                2 => "Дороги, бордюры, тротуары и покрытия",
                3 => "Ограждения и инженерные сети",
                4 => "Рельеф, откосы и характерные линии",
                _ => "Неизвестный этап"
            };
            string stageTag = $"AUTO_STAGE_{stage}";
            PushCameralUndoState($"Мастер оцифровки: Этап {stage}");

            _project.CadEntities.RemoveAll(e => string.Equals(e.BlockName, stageTag, StringComparison.Ordinal));

            var usedCoords = new HashSet<string>();
            foreach (var ent in _project.CadEntities.Where(e => e.IsVisible &&
                (string.Equals(e.BlockName, "USER_STITCHED", StringComparison.Ordinal) ||
                 (e.BlockName ?? "").StartsWith("AUTO_STAGE_", StringComparison.Ordinal))))
            {
                foreach (var p in ent.Points)
                    usedCoords.Add($"{Math.Round(p.X, 2)}_{Math.Round(p.Y, 2)}");
            }

            var freePoints = CameralVisionEngine.SurveyPoints
                .Where(p => !usedCoords.Contains($"{Math.Round(p.X, 2)}_{Math.Round(p.Y, 2)}"))
                .ToList();

            var classified = freePoints
                .Select(pt => (Pt: pt, Info: FieldCodeDictionaryEngine.RefineWithSpatialContext(
                    pt, FieldCodeDictionaryEngine.ClassifyCode(pt.RawCode), CameralVisionEngine.SurveyPoints, _project)))
                .ToList();

            var existingLines = new List<((double X, double Y) A, (double X, double Y) B)>();
            var roadPolygons = new List<List<(double X, double Y)>>();

            foreach (var ent in _project.CadEntities.Where(e => e.IsVisible && e.Points.Count >= 2))
            {
                for (int i = 1; i < ent.Points.Count; i++)
                    existingLines.Add((ent.Points[i - 1], ent.Points[i]));

                if (ent.Points.Count >= 4 &&
                    (ent.Material is "ДОР_МАГ" or "ДОР_КВ" or "ПЛИТА" or "ДОР_ГР" ||
                     ent.LayerName.Contains("Дорог", StringComparison.OrdinalIgnoreCase) ||
                     ent.LayerName.Contains("Асфальт", StringComparison.OrdinalIgnoreCase)))
                {
                    roadPolygons.Add(ent.Points.ToList());
                }
            }

            int added = 0;
            var consumedIds = new HashSet<int>();

            if (stage == 1)
            {
                // ЭТАП 1 «ДОМИКИ»: реальная форма с растра (любые углы), вершины сажаются на пикеты зданий.
                // Никакого принудительного выравнивания под 90°.
                var buildingPts = classified
                    .Where(x => !consumedIds.Contains(x.Pt.Number) &&
                                (x.Info.NormalizedCode is "ДОМ" or "ГАРАЖ" or "ПАВИЛЬОН" or "ТП"))
                    .Select(x => x.Pt)
                    .ToList();

                // Растровый контур получает тип только по кодам полевых пикетов, к которым удалось его привязать.
                var rawContours = _project.CadEntities
                    .Where(e => string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal) &&
                                string.Equals(e.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal) &&
                                string.Equals(e.LayerName, UnderlayVisionGuideEngine.NonGreenLayerName, StringComparison.Ordinal) &&
                                e.Points.Count >= 3)
                    .ToList();
                var processedRasterContours = new HashSet<CadPolylineEntity>();

                foreach (var rawEntity in rawContours)
                {
                    var raw = rawEntity.Points
                        .Select(p => new Point2D(p.X, p.Y))
                        .ToList();

                    if (!FieldPointContourBindingEngine.TryBind(
                            raw, buildingPts, _project, out var binding,
                            corridorMeters: 2.5, snapRadiusMeters: 2.0))
                        continue;

                    if (binding.Type.NormalizedCode is not ("ДОМ" or "ГАРАЖ" or "ПАВИЛЬОН" or "ТП"))
                        continue;
                    if (binding.ElevationsZ.Count != binding.Coordinates.Count)
                        continue;

                    var entHouse = new CadPolylineEntity
                    {
                        LayerName = binding.Type.LayerName,
                        NetworkType = binding.Type.NetworkType,
                        Material = binding.Type.NormalizedCode,
                        BlockName = stageTag,
                        FieldSemantics = $"STAGE={stageTag}|RASTER->FIELD_POINTS|CODE={binding.Type.NormalizedCode}|FIELD={binding.Type.ExtractedSemantics}|SNAPPED={binding.SnappedVertices}|ANCHORS={binding.AnchorPoints.Count}",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsEngineeringNetwork = binding.Type.IsEngineeringNetwork,
                        IsUserEdited = true
                    };

                    for (int i = 0; i < binding.Coordinates.Count; i++)
                    {
                        var point = binding.Coordinates[i];
                        entHouse.Points.Add((point.X, point.Y));
                        entHouse.PointZ.Add(binding.ElevationsZ[i]);
                        entHouse.PointZIsExplicit.Add(double.IsFinite(binding.ElevationsZ[i]));
                    }

                    _project.CadEntities.Add(entHouse);
                    foreach (var anchor in binding.AnchorPoints)
                        consumedIds.Add(anchor.Number);
                    processedRasterContours.Add(rawEntity);
                    added++;
                }

                // Необработанные и неоднозначные контуры остаются на экране для проверки.
                foreach (var processed in processedRasterContours)
                    _project.CadEntities.Remove(processed);

                // Дома, снятые пикетами напрямую (если растр не использовался) — обход по ходу контура
                foreach (var grp in classified
                    .Where(x => !consumedIds.Contains(x.Pt.Number) && x.Info.NormalizedCode is "ДОМ" or "ПАВИЛЬОН" or "ТП")
                    .GroupBy(x => (x.Info.NormalizedCode, x.Info.LayerName)))
                {
                    var info = grp.First().Info;

                    foreach (var chain in BuildGuardedChains(grp.Select(x => x.Pt).ToList(), 22.0, 145.0, true, existingLines, roadPolygons))
                    {
                        if (chain.Count < 3) continue;
                        var closed = new List<FieldSurveyPoint>(chain) { chain[0] };
                        AddStageEntity(info.LayerName, info.NetworkType, info.NormalizedCode, stageTag, false, closed);
                        added++;
                    }
                }

                // Гаражи и ГСК — отдельными боксами, без выезда на дорогу
                var garageRaw = classified
                    .Where(x => !consumedIds.Contains(x.Pt.Number) && x.Info.NormalizedCode == "ГАРАЖ")
                    .Select(x => new FieldPoint(x.Pt.Number, x.Pt.RawCode ?? "ГАРАЖ", x.Pt.X, x.Pt.Y, x.Pt.Z))
                    .ToList();

                var roadPolys2D = roadPolygons
                    .Select(rp => (IReadOnlyList<Point2D>)rp.Select(p => new Point2D(p.X, p.Y)).ToList())
                    .ToList();

                foreach (var box in SmartGeometryEngine.ExtractGarageBoxesSafe(garageRaw, roadPolys2D))
                {
                    var entBox = new CadPolylineEntity
                    {
                        LayerName = box.LayerName,
                        NetworkType = "Здания и сооружения",
                        Material = "ГАРАЖ",
                        BlockName = stageTag,
                        FieldSemantics = $"STAGE={stageTag}|STATUS={box.Status}|{box.Note}",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsUserEdited = true
                    };

                    for (int i = 0; i < box.Coordinates.Count; i++)
                    {
                        entBox.Points.Add((box.Coordinates[i].X, box.Coordinates[i].Y));
                        entBox.PointZ.Add(i < box.ElevationsZ.Count ? box.ElevationsZ[i] : double.NaN);
                        entBox.PointZIsExplicit.Add(false);
                    }

                    _project.CadEntities.Add(entBox);
                    added++;
                }

                // Необработанные исходные растровые контуры и архив остаются в проекте для проверки.

                if (_btnWizardNext != null) _btnWizardNext.Content = "▶ Этап 2: Дороги [F7]";
                SetProminentTrackHint(
                    $"ЭТАП 1 «ДОМИКИ» ГОТОВ ({added} объектов). Проверьте дома, затем нажмите [F7] — программа перейдёт к дорогам, бордюрам и остальной ситуации.",
                    true);
            }
            else if (stage == 2)
            {
                // ЭТАП 2 (по клавише F7): БОРДЮРЫ С ДУГАМИ БЕЗ ВСПЛЕСКОВ, ПРОЕЗЖАЯ ЧАСТЬ, ТРОТУАРЫ, БЕТОННЫЕ ПЛИТЫ
                var curbPts = classified.Where(x => x.Info.NormalizedCode == "БР").Select(x => x.Pt).ToList();

                foreach (var chain in BuildGuardedChains(curbPts, 14.0, 75.0, false, existingLines, roadPolygons))
                {
                    var line2D = chain.Select(p => new Point2D(p.X, p.Y)).ToList();
                    var arced = SmartGeometryEngine.TraceMeasuredArcsAlongPoints(line2D, toleranceM: 0.08);
                    var clean = SmartGeometryEngine.BanSpikesKeepArc(arced, maxTurnDeg: 75.0, maxLateralJumpM: 2.5);
                    if (clean.Count < 2) continue;

                    AddStageEntityFrom2D("Дороги_Бордюры", "Автомобильная дорога", "БР", stageTag, false, clean, chain);
                    added++;
                }

                var asfPts = classified
                    .Where(x => x.Info.NormalizedCode is "ДОР_МАГ" or "ДОР_КВ" or "ДОР_ГР" || (x.Pt.RawCode ?? "").Contains("асф", StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Pt)
                    .ToList();

                if (asfPts.Count >= 3)
                {
                    var ring = BuildPerimeterRingInsideLasso(asfPts);
                    if (ring.Count >= 3)
                    {
                        var poly2D = SmartGeometryEngine.EnsureClosed(ring.Select(p => new Point2D(p.X, p.Y)).ToList());
                        poly2D = SmartGeometryEngine.UntangleSimplePolygon(poly2D);
                        poly2D = SmartGeometryEngine.TraceMeasuredArcsAlongPoints(poly2D, toleranceM: 0.08);
                        poly2D = SmartGeometryEngine.BanSpikesKeepArc(poly2D, maxTurnDeg: 75.0, maxLateralJumpM: 3.0);

                        AddStageEntityFrom2D("Дороги_Асфальт_Покрытие", "Автомобильная дорога", "ДОР_МАГ", stageTag, false, poly2D, asfPts);
                        added++;
                    }
                }

                // Тротуары между бордюрами (<= 2.2 м) и бетонные плиты по ГОСТ
                var curbPolys = _project.CadEntities
                    .Where(e => e.IsVisible && e.Material == "БР" && e.Points.Count >= 2)
                    .Select(e => (IReadOnlyList<Point2D>)e.Points.Select(p => new Point2D(p.X, p.Y)).ToList())
                    .ToList();

                var fieldPts = freePoints.Select(p => new FieldPoint(p.Number, p.RawCode ?? "", p.X, p.Y, p.Z)).ToList();

                foreach (var sw in SmartGeometryEngine.BuildSidewalksFromRoadCurbs(curbPolys, fieldPts, consumedIds, maxSidewalkWidthM: 2.2))
                {
                    var entSw = new CadPolylineEntity
                    {
                        LayerName = sw.LayerName,
                        NetworkType = "Автомобильная дорога",
                        Material = sw.MaterialCode,
                        BlockName = stageTag,
                        FieldSemantics = $"STAGE={stageTag}|{sw.Note}",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsUserEdited = true
                    };

                    for (int i = 0; i < sw.Coordinates.Count; i++)
                    {
                        entSw.Points.Add((sw.Coordinates[i].X, sw.Coordinates[i].Y));
                        entSw.PointZ.Add(i < sw.ElevationsZ.Count ? sw.ElevationsZ[i] : double.NaN);
                        entSw.PointZIsExplicit.Add(false);
                    }

                    _project.CadEntities.Add(entSw);
                    added++;
                }

                var slabPts = classified
                    .Where(x => !consumedIds.Contains(x.Pt.Number) &&
                                x.Info.NormalizedCode == "ПЛИТА" &&
                                (x.Pt.RawCode ?? "").Contains("плит", StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Pt)
                    .ToList();

                var unvisitedSlabs = new HashSet<FieldSurveyPoint>(slabPts);
                while (unvisitedSlabs.Count >= 2)
                {
                    var seed = unvisitedSlabs.First();
                    var cluster = unvisitedSlabs
                        .Where(p => Math.Sqrt((p.X - seed.X) * (p.X - seed.X) + (p.Y - seed.Y) * (p.Y - seed.Y)) <= 6.5)
                        .OrderBy(p => p.Number)
                        .Take(4)
                        .ToList();

                    foreach (var c in cluster) { unvisitedSlabs.Remove(c); consumedIds.Add(c.Number); }

                    var fpCluster = cluster.Select(p => new FieldPoint(p.Number, p.RawCode ?? "БЕТ.ПЛИТ", p.X, p.Y, p.Z)).ToList();
                    var slabRes = SmartGeometryEngine.BuildStandardConcreteSlab(fpCluster);
                    if (slabRes.Coordinates.Count < 3) continue;

                    var entSlab = new CadPolylineEntity
                    {
                        LayerName = slabRes.LayerName,
                        NetworkType = "Бетонное покрытие",
                        Material = slabRes.MaterialCode,
                        BlockName = stageTag,
                        FieldSemantics = $"STAGE={stageTag}|STATUS={slabRes.Status}|{slabRes.Note}",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsUserEdited = true
                    };

                    for (int i = 0; i < slabRes.Coordinates.Count; i++)
                    {
                        entSlab.Points.Add((slabRes.Coordinates[i].X, slabRes.Coordinates[i].Y));
                        entSlab.PointZ.Add(i < slabRes.ElevationsZ.Count ? slabRes.ElevationsZ[i] : double.NaN);
                        entSlab.PointZIsExplicit.Add(false);
                    }

                    _project.CadEntities.Add(entSlab);
                    added++;
                }

                if (_btnWizardNext != null) _btnWizardNext.Content = "▶ Этап 3: Заборы и сети";
                SetProminentTrackHint($"ЭТАП 2 ГОТОВ (дороги, бордюры с дугами, тротуары, плиты: {added} объектов).", true);
            }
            else if (stage == 3)
            {
                // ЭТАП 3: ОГРАЖДЕНИЯ ЧЕРЕЗ ВОРОТА + ИНЖЕНЕРНЫЕ СЕТИ
                var fenceAndGatePts = classified
                    .Where(x => !consumedIds.Contains(x.Pt.Number) && x.Info.NormalizedCode is "ЗАБ" or "ВОРОТА")
                    .Select(x => new FieldPoint(x.Pt.Number, x.Pt.RawCode ?? "ЗАБ", x.Pt.X, x.Pt.Y, x.Pt.Z))
                    .ToList();

                var attachTargets = _project.CadEntities
                    .Where(e => e.IsVisible && e.Points.Count >= 2 &&
                                e.Material is "ДОМ" or "ПАВИЛЬОН" or "ГАРАЖ" or "ПОД_СТ" or "ЗАБ" or "ТП")
                    .Select(e => (e.Material, (IReadOnlyList<Point2D>)e.Points.Select(p => new Point2D(p.X, p.Y)).ToList()))
                    .ToList();

                foreach (var seg in SmartGeometryEngine.BuildFenceWithGatesAndAttachments(fenceAndGatePts, attachTargets))
                {
                    var entFence = new CadPolylineEntity
                    {
                        LayerName = seg.LayerName,
                        NetworkType = "Ограждение",
                        Material = seg.MaterialCode,
                        BlockName = stageTag,
                        FieldSemantics = $"STAGE={stageTag}|STATUS={seg.Status}|{seg.Note}",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsUserEdited = true
                    };

                    for (int i = 0; i < seg.Coordinates.Count; i++)
                    {
                        entFence.Points.Add((seg.Coordinates[i].X, seg.Coordinates[i].Y));
                        entFence.PointZ.Add(i < seg.ElevationsZ.Count ? seg.ElevationsZ[i] : double.NaN);
                        entFence.PointZIsExplicit.Add(false);
                    }

                    _project.CadEntities.Add(entFence);
                    added++;
                }

                foreach (var grp in classified
                    .Where(x => !consumedIds.Contains(x.Pt.Number) && x.Info.NormalizedCode is "МЕТ_ОТБ" or "ПЛАСТ_ОТБ" or "БЕТ_БЛОК")
                    .GroupBy(x => (x.Info.NormalizedCode, x.Info.LayerName)))
                {
                    var info = grp.First().Info;

                    foreach (var chain in BuildGuardedChains(grp.Select(x => x.Pt).ToList(), 16.0, 105.0, false, existingLines, roadPolygons))
                    {
                        AddStageEntity(info.LayerName, info.NetworkType, info.NormalizedCode, stageTag, false, chain);
                        added++;
                    }
                }

                foreach (var grp in classified
                    .Where(x => x.Info.IsEngineeringNetwork && x.Info.Behavior == FieldFeatureBehavior.PolylineFeature)
                    .GroupBy(x => (x.Info.NormalizedCode, x.Info.LayerName)))
                {
                    var info = grp.First().Info;
                    var emptyBarriers = new List<((double X, double Y) A, (double X, double Y) B)>();
                    var emptyRoads = new List<List<(double X, double Y)>>();

                    foreach (var chain in BuildGuardedChains(grp.Select(x => x.Pt).ToList(), 18.0, 85.0, false, emptyBarriers, emptyRoads))
                    {
                        AddStageEntity(info.LayerName, info.NetworkType, info.NormalizedCode, stageTag, true, chain);
                        added++;
                    }
                }

                if (_btnWizardNext != null) _btnWizardNext.Content = "▶ Этап 4: Рельеф и откосы";
                SetProminentTrackHint($"ЭТАП 3 ГОТОВ (ограждения и сети: {added} объектов).", true);
            }
            else if (stage == 4)
            {
                foreach (var grp in classified
                    .Where(x => x.Info.NormalizedCode is "31200010" or "ПОДОШ" or "ПОД_СТ" or "ПРОМОИН" or "ЛЕСТН")
                    .GroupBy(x => (x.Info.NormalizedCode, x.Info.LayerName)))
                {
                    var info = grp.First().Info;

                    foreach (var chain in BuildGuardedChains(grp.Select(x => x.Pt).ToList(), 12.0, 85.0, false, existingLines, roadPolygons))
                    {
                        var line2D = chain.Select(p => new Point2D(p.X, p.Y)).ToList();
                        var clean = SmartGeometryEngine.BanSpikesKeepArc(line2D, maxTurnDeg: 70.0, maxLateralJumpM: 2.0);
                        if (clean.Count < 2) continue;

                        AddStageEntityFrom2D(info.LayerName, info.NetworkType, info.NormalizedCode, stageTag, false, clean, chain);
                        added++;
                    }
                }

                DigitalMapTopologyRulesEngine.SnapAllNearbyNodesAndSlopes(_project);
                DigitalMapTopologyRulesEngine.EnsureAllEntitiesHaveElevationZ(_project);

                if (_btnWizardNext != null) _btnWizardNext.Content = "▶ Мастер: Начать заново (Этап 1)";
                SetProminentTrackHint($"✔ ВСЕ ЭТАПЫ ЗАВЕРШЕНЫ (этап 4: {added} объектов, отметки Z проставлены).", false);
            }

            _project.RebuildLayerStatesFromEntities();
            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            _onProjectUpdated?.Invoke();
            if (TxtWizardStageStatus != null)
                TxtWizardStageStatus.Text = $"Этап {stage}/4 «{stageName}» завершён. Добавлено объектов: {added}. Проверьте результат перед переходом дальше.";
        }

        private static double buildingPointsNearestZ(IReadOnlyList<FieldSurveyPoint> pts, Point2D p)
        {
            if (pts.Count == 0) return double.NaN;
            var nearest = pts.Where(r => double.IsFinite(r.Z))
                .OrderBy(r => (r.X - p.X) * (r.X - p.X) + (r.Y - p.Y) * (r.Y - p.Y))
                .FirstOrDefault();
            if (nearest == null) return double.NaN;
            double distanceSquared = (nearest.X - p.X) * (nearest.X - p.X) +
                                     (nearest.Y - p.Y) * (nearest.Y - p.Y);
            return distanceSquared <= 225.0 ? nearest.Z : double.NaN; // не дальше 15 м от подтверждённой точки
        }

        private void AddStageEntityFrom2D(
            string layer,
            string netType,
            string code,
            string stageTag,
            bool isNet,
            IReadOnlyList<Point2D> pts,
            IReadOnlyList<FieldSurveyPoint> zRef)
        {
            if (pts.Count < 2) return;

            var ent = new CadPolylineEntity
            {
                LayerName = layer,
                NetworkType = netType,
                Material = code,
                BlockName = stageTag,
                FieldSemantics = $"STAGE={stageTag}|ARC_BAN_SPIKES",
                WorkStatus = EngineeringWorkStatus.Existing,
                IsEngineeringNetwork = isNet,
                IsUserEdited = true
            };

            foreach (var p in pts)
            {
                ent.Points.Add((p.X, p.Y));
                ent.PointZ.Add(buildingPointsNearestZ(zRef, p));
                ent.PointZIsExplicit.Add(false);
            }

            _project.CadEntities.Add(ent);
        }

        private void InitAutoCleanTool()
        {
            // Кнопка объявлена в XAML и имеет постоянное место в панели рабочего процесса.
            // Не создавать дубликат динамически.
        }

        private void BtnCamCleanAuto_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Удалить производные результаты автоматической сборки (AUTO_VISION и AUTO_STAGE_*)?\n\n" +
                "Исходные полевые точки, исходный архив растра, принятые RASTER_ACCEPTED-контуры, ручные USER_STITCHED-объекты и исходные CAD-объекты сохраняются.",
                "Очистка автосборки",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;

            PushCameralUndoState("Очистка автосборки");

            int removed = _project.CadEntities.RemoveAll(en =>
                string.Equals(en.BlockName, "AUTO_VISION", StringComparison.Ordinal) ||
                (en.BlockName ?? "").StartsWith("AUTO_STAGE_", StringComparison.Ordinal));

            _wizardCurrentStage = 0;
            if (_btnWizardNext != null) _btnWizardNext.Content = "▶ Мастер: Этап 1 (Домики)";

            _project.RebuildLayerStatesFromEntities();
            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            _onProjectUpdated?.Invoke();

            string status = $"🧹 Удалено производных объектов: {removed}. Исходные точки, архив растра, принятые контуры и ручные USER_STITCHED-объекты сохранены.";
            if (TxtWizardStageStatus != null) TxtWizardStageStatus.Text = status;
            SetProminentTrackHint(status, false);
        }

        private void AddStageEntity(string layer, string netType, string code, string stageTag, bool isNet, List<FieldSurveyPoint> pts)
        {
            var ent = new CadPolylineEntity
            {
                LayerName = layer,
                NetworkType = netType,
                Material = code,
                BlockName = stageTag,
                WorkStatus = EngineeringWorkStatus.Existing,
                IsEngineeringNetwork = isNet,
                IsUserEdited = true
            };

            foreach (var p in pts)
            {
                ent.Points.Add((p.X, p.Y));
                ent.PointZ.Add(p.Z);
                ent.PointZIsExplicit.Add(double.IsFinite(p.Z));
            }
            _project.CadEntities.Add(ent);
        }

        private static List<List<FieldSurveyPoint>> BuildGuardedChains(
            List<FieldSurveyPoint> pool,
            double maxStep,
            double maxTurnDeg,
            bool isClosed,
            List<((double X, double Y) A, (double X, double Y) B)> barriers,
            List<List<(double X, double Y)>> roadPolygons)
        {
            var res = new List<List<FieldSurveyPoint>>();
            var unvisited = new HashSet<FieldSurveyPoint>(pool);

            while (unvisited.Count >= 2)
            {
                var start = unvisited
                    .OrderBy(p => unvisited.Count(o => o != p && Math.Sqrt((o.X - p.X) * (o.X - p.X) + (o.Y - p.Y) * (o.Y - p.Y)) <= maxStep))
                    .ThenBy(p => p.Number)
                    .First();

                unvisited.Remove(start);
                var chain = new List<FieldSurveyPoint> { start };
                var localSegs = new List<((double X, double Y) A, (double X, double Y) B)>();
                double dirX = 0, dirY = 0;
                bool hasDir = false;

                while (unvisited.Count > 0)
                {
                    var cur = chain[^1];
                    FieldSurveyPoint? best = null;

                    var cands = unvisited
                        .Select(c => (Pt: c, Dx: c.X - cur.X, Dy: c.Y - cur.Y, Dist: Math.Sqrt((c.X - cur.X) * (c.X - cur.X) + (c.Y - cur.Y) * (c.Y - cur.Y))))
                        .Where(x => x.Dist >= 0.15 && x.Dist <= maxStep)
                        .OrderBy(x => x.Dist);

                    foreach (var cand in cands)
                    {
                        var pA = (cur.X, cur.Y);
                        var pB = (cand.Pt.X, cand.Pt.Y);

                        if (HasSegmentCrossing(pA, pB, localSegs)) continue;
                        if (HasSegmentCrossing(pA, pB, barriers)) continue;
                        if (SegmentEntersRoadPolygon(pA, pB, roadPolygons)) continue;

                        if (hasDir)
                        {
                            double ux = cand.Dx / cand.Dist, uy = cand.Dy / cand.Dist;
                            double dot = Math.Clamp(dirX * ux + dirY * uy, -1.0, 1.0);
                            if (Math.Acos(dot) * 180.0 / Math.PI > maxTurnDeg) continue;
                        }

                        best = cand.Pt;
                        break;
                    }

                    if (best == null) break;

                    double sd = Math.Sqrt((best.X - cur.X) * (best.X - cur.X) + (best.Y - cur.Y) * (best.Y - cur.Y));
                    dirX = (best.X - cur.X) / sd;
                    dirY = (best.Y - cur.Y) / sd;
                    hasDir = true;

                    localSegs.Add(((cur.X, cur.Y), (best.X, best.Y)));
                    chain.Add(best);
                    unvisited.Remove(best);
                }

                // Встраиваем оставшиеся рядом внешние углы того же здания (80°/90°/45°), если не попали в первый проход
                if (isClosed && chain.Count >= 3 && unvisited.Count > 0)
                {
                    var orphans = unvisited
                        .Where(o => chain.Any(c => Math.Sqrt((c.X - o.X) * (c.X - o.X) + (c.Y - o.Y) * (c.Y - o.Y)) <= maxStep * 0.85))
                        .ToList();

                    foreach (var orph in orphans)
                    {
                        int bestEdge = -1;
                        double bestDelta = double.MaxValue;

                        for (int i = 0; i < chain.Count; i++)
                        {
                            var a = chain[i];
                            var b = chain[(i + 1) % chain.Count];
                            var pO = (orph.X, orph.Y);

                            if (HasSegmentCrossing((a.X, a.Y), pO, barriers) || HasSegmentCrossing(pO, (b.X, b.Y), barriers)) continue;
                            if (SegmentEntersRoadPolygon((a.X, a.Y), pO, roadPolygons) || SegmentEntersRoadPolygon(pO, (b.X, b.Y), roadPolygons)) continue;

                            double dOld = Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
                            double dNew = Math.Sqrt((a.X - orph.X) * (a.X - orph.X) + (a.Y - orph.Y) * (a.Y - orph.Y)) +
                                          Math.Sqrt((orph.X - b.X) * (orph.X - b.X) + (orph.Y - b.Y) * (orph.Y - b.Y));

                            if (dNew - dOld < bestDelta) { bestDelta = dNew - dOld; bestEdge = i + 1; }
                        }

                        if (bestEdge >= 0) { chain.Insert(bestEdge, orph); unvisited.Remove(orph); }
                    }
                }

                if (chain.Count >= (isClosed ? 3 : 2))
                {
                    barriers.AddRange(localSegs);
                    res.Add(chain);
                }
            }

            return res;
        }

        private static bool SegmentEntersRoadPolygon((double X, double Y) a, (double X, double Y) b, List<List<(double X, double Y)>> polys)
        {
            if (polys.Count == 0) return false;

            var mid = ((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);
            return polys.Any(poly => SmartGeometryEngine.PointInPolygon(
                poly.Select(p => new Point2D(p.X, p.Y)).ToList(),
                new Point2D(mid.Item1, mid.Item2)));
        }

        private static bool HasSegmentCrossing((double X, double Y) a, (double X, double Y) b, List<((double X, double Y) A, (double X, double Y) B)> segs)
        {
            foreach (var s in segs)
            {
                if ((Math.Abs(a.X - s.A.X) < 0.03 && Math.Abs(a.Y - s.A.Y) < 0.03) ||
                    (Math.Abs(a.X - s.B.X) < 0.03 && Math.Abs(a.Y - s.B.Y) < 0.03) ||
                    (Math.Abs(b.X - s.A.X) < 0.03 && Math.Abs(b.Y - s.A.Y) < 0.03) ||
                    (Math.Abs(b.X - s.B.X) < 0.03 && Math.Abs(b.Y - s.B.Y) < 0.03))
                    continue;

                if (SmartGeometryEngine.SegmentsIntersect(
                        new Point2D(a.X, a.Y), new Point2D(b.X, b.Y),
                        new Point2D(s.A.X, s.A.Y), new Point2D(s.B.X, s.B.Y)))
                    return true;
            }
            return false;
        }
    }
}
