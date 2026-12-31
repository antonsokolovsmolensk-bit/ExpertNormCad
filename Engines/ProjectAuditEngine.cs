using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ExpertNormCAD.Engines
{
    public static class ProjectAuditEngine
    {
        public static void RunFullAudit(UnifiedProjectModel project, NormativeDatabase normDb)
        {
            project.AuditResults.Clear();

            // Тайминги этапов: видно, какая проверка держит аудит минутами
            var timings = new List<(string Stage, long Ms)>();
            void Timed(string name, Action action)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                action();
                sw.Stop();
                timings.Add((name, sw.ElapsedMilliseconds));
            }

            Timed("Нагрузки и геология", () => AuditLoadsAndGeology(project));
            Timed("Гидравлика и глубина промерзания", () => AuditHydraulicsAndFrostDepth(project));
            Timed("Пересечения сетей с дорогами", () => AuditNetworkCrossingsWithRoads(project));
            Timed("Висячие сети", () => AuditDanglingNetworks(project));
            Timed("Планшеты администрации", () => AuditAdminTabletsDiscrepancies(project));
            Timed("Балансодержатели", () => AuditBalanceHolders(project));
            Timed("Договоры", () => AuditContracts(project));
            Timed("Сметы", () => AuditEstimatesAndVolumes(project));
            Timed("Текст и нормативы", () => AuditReportTextAndNormatives(project, normDb));
            Timed("ПОС/ОДД и сети", () => AuditPosOddDemolitionAndNetworks(project));
            Timed("Чертежи ПОС/ОДД", () => PosOddDwgDeepAuditExtension.RunDeepPosOddAudit(project));

            var deduplicated = new List<AuditIssueAndImprovement>(project.AuditResults.Count);
            foreach (var item in project.AuditResults.OrderBy(i => i.Severity).ThenBy(i => i.Category))
            {
                if (item.HasCoordinates)
                {
                    bool isDup = deduplicated.Any(existing =>
                        existing.HasCoordinates &&
                        existing.Category == item.Category &&
                        existing.BalanceHolderTag == item.BalanceHolderTag &&
                        Dist((existing.TargetX, existing.TargetY), (item.TargetX, item.TargetY)) < 1.5 &&
                        string.Equals(existing.NormativeReference, item.NormativeReference, StringComparison.OrdinalIgnoreCase));
                    if (isDup) continue;
                }
                deduplicated.Add(item);
            }

            project.AuditResults.Clear();
            project.AuditResults.AddRange(deduplicated);

            // Раньше здесь стояло жёсткое «не более 60 на категорию», и 913 записей
            // превращались в одну строку «устранить причину массовых замечаний».
            // Теперь сырые записи сохраняются, а свёртку по причине и слою делает
            // приложение отчёта (TechnicalAuditEngine.BuildGeometryAppendix).

            // Диагностика: что именно дало замечания (топ-10 категорий)
            try
            {
                var top = project.AuditResults
                    .GroupBy(a => a.Category)
                    .OrderByDescending(g => g.Count())
                    .Take(10)
                    .Select(g => $"{g.Key}: {g.Count()}");
                SessionBlackBoxLogger.Log("Аудит", "Тайминги этапов — " +
                    string.Join(" | ", timings.Select(x => $"{x.Stage}: {x.Ms / 1000.0:0.0} с")) +
                    $" | ВСЕГО: {timings.Sum(x => x.Ms) / 1000.0:0.0} с");
                SessionBlackBoxLogger.Log("Аудит", "Категории замечаний — " + string.Join(" | ", top));
            }
            catch { }
        }

        private static List<CadPolylineEntity> GetActiveEntitiesInBoundary(UnifiedProjectModel project)
        {
            var visibleLayers = new HashSet<string>(
                project.LayerStates.Where(l => l.IsVisible && l.WorkStatus != EngineeringWorkStatus.Dismantled).Select(l => l.LayerName),
                StringComparer.OrdinalIgnoreCase);

            var excludedFiles = new HashSet<string>(
                project.SourceFiles.Where(f => !f.IsIncluded).Select(f => f.FileName),
                StringComparer.OrdinalIgnoreCase);

            return project.CadEntities.Where(e =>
            {
                if (e.Points.Count < 2) return false;
                if (e.WorkStatus == EngineeringWorkStatus.Dismantled) return false;
                if (!string.IsNullOrEmpty(e.SourceFileName) && excludedFiles.Contains(e.SourceFileName)) return false;
                if (project.LayerStates.Count > 0 && !visibleLayers.Contains(e.LayerName)) return false;
                if (project.ProjectBoundaryPolygon.Count >= 3 && !e.Points.Any(p => project.IsPointInsideProjectBoundary(p.X, p.Y, 1.0)))
                    return false;
                return true;
            }).ToList();
        }


        private static string MapNetworkToSixProfile(string networkTypeOrText)
        {
            string s = (networkTypeOrText ?? string.Empty).ToLowerInvariant();
            if (s.Contains("газ") || s.Contains("гс")) return "Газ";
            if (s.Contains("связ") || s.Contains("ростелеком") || s.Contains("волс")) return "Связь";
            if (s.Contains("вод") || s.Contains("в1") || s.Contains("в2")) return "Вода";
            if (s.Contains("тепл") || s.Contains("тс") || s.Contains("гвс")) return "Теплоснабжение";
            if (s.Contains("канал") || s.Contains("ливн") || s.Contains("к1") || s.Contains("к2")) return "Канализация";
            if (s.Contains("электр") || s.Contains("кабел") || s.Contains("лэп") || s.Contains("впэс") || s.Contains("освещ") || s.Contains("владсвет") || s.Contains("эс")) return "Энергетика";
            return "Нормативы";
        }

        private static bool IsUnpavedOrDirtRoad(CadPolylineEntity road)
        {
            string info = $"{road.LayerName} {road.Material}".ToLowerInvariant();
            if (info.Contains("грунт") || info.Contains("полев") || info.Contains("лесн") ||
                info.Contains("просел") || info.Contains("щеб") || info.Contains("грав") || info.Contains("троп"))
                return true;

            return false;
        }

        private static void AuditLoadsAndGeology(UnifiedProjectModel project)
        {
            if (project.SoilLayers.Count == 0 && project.SourceFiles.Count > 0)
            {
                project.AuditResults.Add(new AuditIssueAndImprovement
                {
                    Severity = IssueSeverity.Critical,
                    Category = IssueCategory.LoadsAndGeology,
                    BalanceHolderTag = "Нормативы",
                    Location = "Сводная модель (ИГИ)",
                    NormativeReference = "СП 47.13330.2016 / СП 22.13330.2016",
                    ProblemDescription = "В единой модели отсутствуют характеристики инженерно-геологических элементов (ИГЭ).",
                    WasValue = "Данные ИГИ не загружены",
                    ProposedImprovement = "Загрузить ведомость ИГЭ (Excel/PDF из CREDO Геология) для привязки модуля деформации E и плотности грунта к расчёту нагрузок.",
                    ActionButtonTitle = "Загрузить файл ИГИ",
                    ActionCode = "LOAD_FILE"
                });
            }

            foreach (var soil in project.SoilLayers)
            {
                if (soil.DeformationModulusMPa > 0 && soil.DeformationModulusMPa < 8.0)
                {
                    project.AuditResults.Add(new AuditIssueAndImprovement
                    {
                        Severity = IssueSeverity.Warning,
                        Category = IssueCategory.LoadsAndGeology,
                        BalanceHolderTag = "Нормативы",
                        Location = $"Слой {soil.IgeCode} ({soil.SoilName})",
                        NormativeReference = "СП 22.13330.2016 п. 5.6 / СП 34.13330.2021",
                        ProblemDescription = $"Слабый грунт основания (E = {soil.DeformationModulusMPa:F1} МПа < 8.0 МПа). Риск осадки насыпи и труб.",
                        WasValue = $"Естественное основание (E = {soil.DeformationModulusMPa:F1} МПа)",
                        ProposedImprovement = "Предусмотреть песчано-щебёночную подушку или армирование геосинтетикой с пересчётом осадки.",
                        ActionButtonTitle = "Внести решение в отчёт",
                        ActionCode = "ACCEPT_TEXT"
                    });
                }
            }
        }

        private static void AuditHydraulicsAndFrostDepth(UnifiedProjectModel project)
        {
            double minAllowedDepth = Math.Max(0.7, project.FrostDepthMeters - 0.3);
            var activeEntities = GetActiveEntitiesInBoundary(project);

            var gravityNets = activeEntities
                .Where(e => !e.IsProposedOptimization && !e.LayerName.StartsWith("[Планшет_Адм]") && e.IsEngineeringNetwork &&
                            (e.NetworkType.Contains("Канализация") || e.NetworkType.Contains("Ливневая")))
                .ToList();

            var waterNets = activeEntities
                .Where(e => !e.IsProposedOptimization && !e.LayerName.StartsWith("[Планшет_Адм]") && e.IsEngineeringNetwork && e.NetworkType.Contains("Водопровод"))
                .Select(w => (Net: w, MinX: w.Points.Min(p => p.X), MaxX: w.Points.Max(p => p.X), MinY: w.Points.Min(p => p.Y), MaxY: w.Points.Max(p => p.Y)))
                .ToList();

            foreach (var net in gravityNets)
            {
                string tag = MapNetworkToSixProfile(net.NetworkType);
                double totalLen = 0;
                for (int i = 0; i < net.Points.Count - 1; i++)
                    totalLen += Dist(net.Points[i], net.Points[i + 1]);

                if (net.InvertDepthM > 0 && net.InvertDepthM < minAllowedDepth)
                {
                    project.AuditResults.Add(new AuditIssueAndImprovement
                    {
                        Severity = IssueSeverity.Critical,
                        Category = IssueCategory.HydraulicsAndStormDrain,
                        BalanceHolderTag = tag,
                        Location = $"Слой «{net.LayerName}» (ID {net.HandleId})",
                        NormativeReference = "СП 32.13330.2018 п. 6.2.4 / СП 131.13330.2020",
                        ProblemDescription = $"Глубина заложения ({net.InvertDepthM:F2} м) выше границы промерзания ({project.Region}: {project.FrostDepthMeters:F2} м).",
                        WasValue = $"Глубина {net.InvertDepthM:F2} м",
                        ProposedImprovement = $"Заглубить лоток до {minAllowedDepth:F2} м или применить утепление ЭППС.",
                        HasCoordinates = true,
                        TargetX = net.Points[0].X,
                        TargetY = net.Points[0].Y,
                        ActionButtonTitle = "Внести утепление в отчёт",
                        ActionCode = "ACCEPT_TEXT"
                    });
                }

                if (net.DiameterMm <= 0 && totalLen >= 5.0)
                {
                    project.AuditResults.Add(new AuditIssueAndImprovement
                    {
                        Severity = IssueSeverity.Warning,
                        Category = IssueCategory.HydraulicsAndStormDrain,
                        BalanceHolderTag = tag,
                        Location = $"{net.NetworkType} — слой «{net.LayerName}» ({totalLen:F1} м)",
                        NormativeReference = "СП 32.13330.2018 п. 5.4 / ГОСТ 21.604-82",
                        ProblemDescription = $"На участке «{net.NetworkType}» длиной {totalLen:F1} м не указан диаметр трубопровода.",
                        WasValue = "Диаметр не указан",
                        ProposedImprovement = "Указать диаметр (не менее Ø150 мм для дворовой К1 и Ø200 мм для уличной К1/К2) или перенести с планшета.",
                        HasCoordinates = true,
                        TargetX = net.Points[0].X,
                        TargetY = net.Points[0].Y,
                        ActionButtonTitle = "Показать участок на схеме",
                        ActionCode = "ACCEPT_TEXT"
                    });
                }

                if (net.PointZ.Count == net.Points.Count)
                {
                    for (int i = 0; i < net.Points.Count - 1; i++)
                    {
                        double z1 = net.PointZ[i];
                        double z2 = net.PointZ[i + 1];
                        if (z1 <= 1.0 || z2 <= 1.0) continue;

                        double len = Dist(net.Points[i], net.Points[i + 1]);
                        if (len < 1.5) continue;

                        double slope = (z1 - z2) / len;
                        double minSlope = net.DiameterMm >= 300 ? 0.005 : (net.DiameterMm >= 200 ? 0.007 : 0.008);

                        if (Math.Abs(slope) < minSlope)
                        {
                            project.AuditResults.Add(new AuditIssueAndImprovement
                            {
                                Severity = IssueSeverity.Critical,
                                Category = IssueCategory.HydraulicsAndStormDrain,
                                BalanceHolderTag = tag,
                                Location = $"{net.NetworkType} — слой «{net.LayerName}» ({net.Points[i].X:F1}; {net.Points[i].Y:F1})",
                                NormativeReference = "СП 32.13330.2018 п. 5.5.1 (минимальные уклоны)",
                                ProblemDescription = $"Недостаточный уклон самотёчной трубы (i = {Math.Abs(slope):F4} < {minSlope:F3}, перепад {Math.Abs(z1 - z2):F2} м на {len:F1} м).",
                                WasValue = $"i = {Math.Abs(slope):F4}",
                                ProposedImprovement = $"Увеличить уклон не менее {minSlope:F3} или увеличить диаметр трубопровода.",
                                HasCoordinates = true,
                                TargetX = net.Points[i].X,
                                TargetY = net.Points[i].Y,
                                ActionButtonTitle = "Показать участок на схеме",
                                ActionCode = "ACCEPT_TEXT"
                            });
                            break;
                        }
                        else if (Math.Abs(slope) > 0.15)
                        {
                            project.AuditResults.Add(new AuditIssueAndImprovement
                            {
                                Severity = IssueSeverity.Warning,
                                Category = IssueCategory.HydraulicsAndStormDrain,
                                BalanceHolderTag = tag,
                                Location = $"{net.NetworkType} — слой «{net.LayerName}» ({net.Points[i].X:F1}; {net.Points[i].Y:F1})",
                                NormativeReference = "СП 32.13330.2018 п. 6.3.4 (перепадные колодцы)",
                                ProblemDescription = $"Сверхнормативный уклон на рельефе (i = {Math.Abs(slope):F3} > 0.150, перепад {Math.Abs(z1 - z2):F2} м).",
                                WasValue = $"i = {Math.Abs(slope):F3}",
                                ProposedImprovement = "Предусмотреть устройство перепадного колодца для гашения энергии потока.",
                                HasCoordinates = true,
                                TargetX = net.Points[i].X,
                                TargetY = net.Points[i].Y,
                                ActionButtonTitle = "Внести перепадный колодец",
                                ActionCode = "ACCEPT_TEXT"
                            });
                            break;
                        }
                    }
                }

                if (net.NetworkType.Contains("Канализация (К1)"))
                {
                    var mid = net.Points[net.Points.Count / 2];
                    foreach (var w in waterNets)
                    {
                        // Две существующие трубы на топосъёмке — не наш дефект: сравниваем,
                        // только если хотя бы одна из сетей проектируемая.
                        if (net.WorkStatus != EngineeringWorkStatus.Projected &&
                            w.Net.WorkStatus != EngineeringWorkStatus.Projected)
                            continue;

                        // Вода с водой, К1 с К1, кабель с кабелем в одном пучке — не конфликт
                        if (string.Equals(net.NetworkType, w.Net.NetworkType, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (ClassifyEntityBucket(w.Net) == CadGeometryBucket.IgnoredDraftOrSection ||
                            ClassifyEntityBucket(net) == CadGeometryBucket.IgnoredDraftOrSection)
                            continue;

                        if (mid.X < w.MinX - 2.0 || mid.X > w.MaxX + 2.0 || mid.Y < w.MinY - 2.0 || mid.Y > w.MaxY + 2.0)
                            continue;

                        double dToWater = MinDistanceToPolylineSegments(mid, w.Net.Points);
                        if (dToWater > 0.05 && dToWater < 1.5)
                        {
                            project.AuditResults.Add(new AuditIssueAndImprovement
                            {
                                Severity = IssueSeverity.Critical,
                                Category = IssueCategory.HydraulicsAndStormDrain,
                                BalanceHolderTag = "Канализация",
                                Location = $"Сближение К1 «{net.LayerName}» и В1 «{w.Net.LayerName}» ({mid.X:F1}; {mid.Y:F1})",
                                NormativeReference = "СП 42.13330.2016 табл. 12.5",
                                ProblemDescription = $"Нарушено минимальное расстояние в свету между К1 и В1: {dToWater:F2} м < 1.50 м.",
                                WasValue = $"Расстояние {dToWater:F2} м",
                                ProposedImprovement = "Разнести трассы К1 и В1 не менее чем на 1.5 м в свету либо заключить водопровод в стальной футляр.",
                                HasCoordinates = true,
                                TargetX = mid.X,
                                TargetY = mid.Y,
                                ActionButtonTitle = "Показать сближение на схеме",
                                ActionCode = "ACCEPT_TEXT"
                            });
                            break;
                        }
                    }
                }
            }
        }
        /// <summary>
        /// Площадные и вспомогательные слои (разбивка, борта, ограждения, покрытия, газоны,
        /// разметка, знаки, зоны, уклоноуказатели) — не линейные коммуникации.
        /// Углы пересечения и сближения к ним неприменимы: одно правило для всех объектов.
        /// </summary>
        /// <summary>Фактические счётчики последнего распределения геометрии (для «Полноты аудита»).</summary>
        public static int LastRoadAxesCount { get; private set; }
        public static int LastProposedCount { get; private set; }
        public static int LastExistingCount { get; private set; }
        public static int LastQuarantinedCount { get; private set; }

        private enum CadGeometryBucket
        {
            IgnoredDraftOrSection,
            RoadAxisOnly,
            ProposedNetwork,
            ExistingSubbase
        }

        private static readonly Regex RxSectionOrDetailLayer = new(
            @"(?:разрез|профил|сечени|узел|детал|фрагмент|схем\w*\s*монтаж|рамк|штамп|таблиц|ведомост|штрих|откос|рельеф|горизонтал|выноск|\bтекст|демонтаж|снос|удаля|зачерк|_оз_|охранн|огражден|\bборт|бордюр|разбивк|разметк|\bзнак|тротуар|газон|покрыт|вертикалк|уклоноуказ|изолини|пикет|подоснов|топо|\bось|axis)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Слои топосъёмки М 1:500: «06 ВОДОПРОВОД», «10 КАНАЛИЗАЦИЯ», а также английские
        /// water/sewer/topo — это существующая подоснова, а не проектные решения.
        /// </summary>
        private static readonly Regex RxTopoClassifierLayer = new(
            @"(?:^(?:0[1-9]|1[0-9])\s*(?:водопровод|канализац|теплосет|электрокабел|связь|газопровод|сети|линия)|^(?:water|sewer|drain|electric|telecom|heat|gas|topo)(?:[\s_-]|$))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Проектные разделы ПД по ПП РФ № 87 (ТКР, ИОС, КР, АР, ПЗУ, ГП, ПОС, ОДД, ПБ).</summary>
        private static readonly Regex RxStandardDesignSectionFile = new(
            @"(?<![А-ЯЁA-Z0-9])(?:ТКР|ИОС\d*|КР\d*|АР|ПЗУ|ГП|ПОС|ОДД|ПБ)(?![А-ЯЁA-Z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxStrictRoadAxisLayer = new(
            @"(?:(?:^|[\s_-])ось(?:[\s_-]|$)|axis|трасса\s*(?:авто)?дорог)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxProposedMarker = new(
            @"(?:ик_проект|(?:^|[\s_-])(?:ткр|пр|проект|нов)(?:[\s_.-]|$)|new|prop)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxExistingMarker = new(
            @"(?:сущ|топо|подоснов|exist|old)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Замкнутая полилиния (контур) или открытая (ось/трасса) — по совпадению концов.</summary>
        private static bool IsClosedEntity(CadPolylineEntity en)
        {
            if (en.Points.Count < 3) return false;
            var a = en.Points[0];
            var b = en.Points[^1];
            return Math.Abs(a.X - b.X) <= 0.5 && Math.Abs(a.Y - b.Y) <= 0.5;
        }

        private static bool IsOpenPolyline(CadPolylineEntity en) => !IsClosedEntity(en);

        /// <summary>Распределяет геометрию по изолированным корзинам до запуска проверок.</summary>
        private static CadGeometryBucket ClassifyEntityBucket(CadPolylineEntity en)
        {
            if (en.Points.Count < 2)
                return CadGeometryBucket.IgnoredDraftOrSection;

            string layer = en.LayerName ?? string.Empty;
            string file = en.SourceFileName ?? string.Empty;

            if (RxSectionOrDetailLayer.IsMatch(layer) ||
                Regex.IsMatch(file, @"(?:разрез|профиль|узел|сечени|демонтаж|разборк|стройгенплан|городок)", RegexOptions.IgnoreCase))
                return CadGeometryBucket.IgnoredDraftOrSection;

            if (en.WorkStatus == EngineeringWorkStatus.Dismantled)
                return CadGeometryBucket.IgnoredDraftOrSection;

            if (RxStrictRoadAxisLayer.IsMatch(layer))
                return CadGeometryBucket.RoadAxisOnly;

            if (IsOpenPolyline(en) && layer.Contains("автомобильные дороги", StringComparison.OrdinalIgnoreCase))
                return CadGeometryBucket.RoadAxisOnly;

            if (!en.IsEngineeringNetwork)
                return CadGeometryBucket.IgnoredDraftOrSection;

            // 1. Явный проектный маркер в имени слоя — единственный пропуск в ProposedNetwork
            bool isExplicitProposedInLayer = RxProposedMarker.IsMatch(layer);

            // 2. Топосъёмка М 1:500 (01..19, Water/Sewer/...) без проектного маркера — ВСЕГДА подоснова,
            //    даже если файл чертежа проектный (ТКР.*).
            if (!isExplicitProposedInLayer &&
                (RxTopoClassifierLayer.IsMatch(layer) || RxExistingMarker.IsMatch(layer)))
                return CadGeometryBucket.ExistingSubbase;

            if (isExplicitProposedInLayer)
                return CadGeometryBucket.ProposedNetwork;

            return CadGeometryBucket.ExistingSubbase;
        }

        private static void PartitionCadIntoBuckets(
            IEnumerable<CadPolylineEntity> source,
            out List<CadPolylineEntity> roadAxes,
            out List<CadPolylineEntity> proposedNetworks,
            out List<CadPolylineEntity> existingSubbase,
            out int ignored)
        {
            roadAxes = new List<CadPolylineEntity>();
            proposedNetworks = new List<CadPolylineEntity>();
            existingSubbase = new List<CadPolylineEntity>();
            ignored = 0;

            foreach (var en in source)
            {
                switch (ClassifyEntityBucket(en))
                {
                    case CadGeometryBucket.RoadAxisOnly: roadAxes.Add(en); break;
                    case CadGeometryBucket.ProposedNetwork: proposedNetworks.Add(en); break;
                    case CadGeometryBucket.ExistingSubbase: existingSubbase.Add(en); break;
                    default: ignored++; break;
                }
            }
        }

        internal static bool IsRealProjectPipeOrCable(CadPolylineEntity en) =>
            ClassifyEntityBucket(en) == CadGeometryBucket.ProposedNetwork;

        internal static bool IsRealRoadCarriagewayOrAxis(CadPolylineEntity en) =>
            ClassifyEntityBucket(en) == CadGeometryBucket.RoadAxisOnly;

        internal static bool IsAreaOrAuxiliaryLayer(string? layerName)
        {
            if (string.IsNullOrWhiteSpace(layerName)) return false;
            return Regex.IsMatch(layerName,
                @"разбивк|борт|огражд|покрыт|газон|тротуар|разметк|знак|зон[аы]|площадк|" +
                @"освещ|опор[аы]?\b|вертикалк|уклоноуказ|штриховк|застройк|растительн|растит|" +
                @"рельеф|горизонт|изолини|сетк[аи]\s*координ|километров|пикет",
                RegexOptions.IgnoreCase);
        }

        private static void AuditNetworkCrossingsWithRoads(UnifiedProjectModel project)
        {
            var activeEntities = GetActiveEntitiesInBoundary(project);
            PartitionCadIntoBuckets(activeEntities,
                out var roadAxes, out var proposedNetworks, out var existingSubbase, out int ignoredBuckets);

            LastRoadAxesCount = roadAxes.Count;
            LastProposedCount = proposedNetworks.Count;
            LastExistingCount = existingSubbase.Count;
            LastQuarantinedCount = ignoredBuckets;

            ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Аудит",
                $"Корзины геометрии: осей дорог {roadAxes.Count}, проектируемых сетей {proposedNetworks.Count}, " +
                $"существующая подоснова {existingSubbase.Count}, карантин (разрезы/профили/демонтаж) {ignoredBuckets}");

            var roads = roadAxes.Where(e => !IsUnpavedOrDirtRoad(e)).ToList();
            var pipes = proposedNetworks.Where(e => !e.IsProposedOptimization).ToList();

            if (roads.Count == 0 || pipes.Count == 0) return;

            // Попарный анализ «дорога × сеть» квадратичен. Вместо подвыборки (теряли находки)
            // идём блоками по 60 дорог и берём только сети, чей bbox пересекает блок.
            int totalRoads = roads.Count, totalPipes = pipes.Count;

            (double MinX, double MinY, double MaxX, double MaxY) Bbox(CadPolylineEntity e)
            {
                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                foreach (var p in e.Points)
                {
                    if (p.X < minX) minX = p.X;
                    if (p.Y < minY) minY = p.Y;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Y > maxY) maxY = p.Y;
                }
                return (minX, minY, maxX, maxY);
            }

            var pipeBoxes = pipes.Select(p => (Pipe: p, Box: Bbox(p))).ToList();
            var analysis = new List<AuditIssueAndImprovement>();
            const double margin = 40.0;
            int maxCandidates = 0;
            long pairChecks = 0;

            for (int i = 0; i < roads.Count; i += 60)
            {
                var roadChunk = roads.Skip(i).Take(60).ToList();
                var rb = roadChunk.Select(Bbox).ToList();
                double minX = rb.Min(b => b.MinX) - margin, minY = rb.Min(b => b.MinY) - margin;
                double maxX = rb.Max(b => b.MaxX) + margin, maxY = rb.Max(b => b.MaxY) + margin;

                var candidates = pipeBoxes
                    .Where(pb => pb.Box.MaxX >= minX && pb.Box.MinX <= maxX &&
                                 pb.Box.MaxY >= minY && pb.Box.MinY <= maxY)
                    .Select(pb => pb.Pipe)
                    .ToList();

                if (candidates.Count == 0) continue;
                if (candidates.Count > maxCandidates) maxCandidates = candidates.Count;
                pairChecks += (long)roadChunk.Count * candidates.Count;

                analysis.AddRange(GostNetworkRouter.AnalyzeRoadCrossings(roadChunk, candidates));
            }

            analysis = analysis
                .GroupBy(a => (a.Location ?? string.Empty) + "|" + (a.ProblemDescription ?? string.Empty))
                .Select(g => g.First())
                .ToList();

            ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Аудит",
                $"Пересечения сетей с дорогами: дорог {totalRoads}, сетей {totalPipes}, " +
                $"макс. кандидатов на блок {maxCandidates}, проверено пар ~{pairChecks:N0} (без подвыборки).");
            foreach (var item in analysis)
            {
                item.BalanceHolderTag = MapNetworkToSixProfile(item.Location);
                item.ActionButtonTitle = "Отрисовать обход 90° на плане";
                item.ActionCode = "DRAW_ROUTE_90";
                project.AuditResults.Add(item);
            }
        }

        private static void AuditDanglingNetworks(UnifiedProjectModel project)
        {
            var activeEntities = GetActiveEntitiesInBoundary(project);
            var buildings = activeEntities
            .Where(e =>
            {
                string l = e.LayerName.ToLowerInvariant();
                return e.NetworkType == "Здания и сооружения" ||
    l.Contains("здан") || l.Contains("паркинг") || l.Contains("строен") ||
    l.Contains("дом") || l.Contains("сооруж") || l.Contains("кнс") ||
    l.Contains("тп") || l.Contains("камер") || l.Contains("колод");
            })
            .ToList();
            var boundaryPolys = activeEntities
            .Where(e => e.LayerName.ToLowerInvariant().Contains("границ") || e.LayerName.ToLowerInvariant().Contains("съёмк") || e.LayerName.ToLowerInvariant().Contains("съемк"))
            .ToList();
            PartitionCadIntoBuckets(activeEntities,
                out _, out var proposedForEnds, out _, out _);

            var targetNets = proposedForEnds
            .Where(e => !e.IsProposedOptimization && e.Points.Count >= 2)
            .Where(e =>
            (e.NetworkType.Contains("Водопровод") || e.NetworkType.Contains("Тепловые") || e.NetworkType.Contains("Канализация") || e.NetworkType.Contains("Ливневая") || e.NetworkType.Contains("Газопровод")))
            .ToList();
            var deadEndCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // Проверяем ВСЕ сети: вместо перебора «каждый конец против всех» берём только те сети,
            // чей bbox попадает в окно 5 м вокруг точки (кандидатов единицы).
            (double MinX, double MinY, double MaxX, double MaxY) BboxOf(CadPolylineEntity e)
            {
                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                foreach (var p in e.Points)
                {
                    if (p.X < minX) minX = p.X;
                    if (p.Y < minY) minY = p.Y;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Y > maxY) maxY = p.Y;
                }
                return (minX, minY, maxX, maxY);
            }

            var netBoxes = targetNets.Select(n => (Net: n, Box: BboxOf(n))).ToList();
            ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Аудит",
                $"Проверка тупиков сетей: сетей {targetNets.Count} (полный обход, bbox-кандидаты).");

            foreach (var net in targetNets)
            {
                var endpoints = new[] { net.Points.First(), net.Points.Last() };
                foreach (var pt in endpoints)
                {
                    if (buildings.Any(b => MinDistanceToPolylineSegments(pt, b.Points) <= 4.0 || IsPointInsidePolygon(pt, b.Points)))
                        continue;
                    var nearby = netBoxes
                        .Where(nb => nb.Net != net &&
                                     pt.X >= nb.Box.MinX - 2.5 && pt.X <= nb.Box.MaxX + 2.5 &&
                                     pt.Y >= nb.Box.MinY - 2.5 && pt.Y <= nb.Box.MaxY + 2.5)
                        .Select(nb => nb.Net)
                        .ToList();

                    if (nearby.Any(other => MinDistanceToPolylineSegments(pt, other.Points) <= 2.5))
                        continue;
                    if (boundaryPolys.Any(b => MinDistanceToPolylineSegments(pt, b.Points) <= 4.5))
                        continue;
                    // Выход на принудительную границу объекта (точка подключения) не считается обрывом
                    if (project.ProjectBoundaryPolygon.Count >= 3 &&
                    MinDistanceToPolylineSegments(pt, project.ProjectBoundaryPolygon) <= 2.5)
                        continue;
                    deadEndCounts.TryGetValue(net.NetworkType, out int seenForType);
                    if (seenForType >= 4)
                    {
                        deadEndCounts[net.NetworkType] = seenForType + 1;
                        continue;
                    }
                    deadEndCounts[net.NetworkType] = seenForType + 1;

                    project.AuditResults.Add(new AuditIssueAndImprovement
                    {
                        Severity = IssueSeverity.Warning,
                        Category = IssueCategory.HydraulicsAndStormDrain,
                        BalanceHolderTag = MapNetworkToSixProfile(net.NetworkType),
                        Location = $"{net.NetworkType} — слой «{net.LayerName}» (тупик {pt.X:F1}; {pt.Y:F1})",
                        NormativeReference = "СП 42.13330.2016 / СП 31.13330.2021 / СП 124.13330.2012",
                        ProblemDescription = $"Трасса «{net.NetworkType}» обрывается в никуда внутри границ объекта (не доходит до здания, камеры или другой сети).",
                        WasValue = $"Тупиковый конец сети ({pt.X:F1}; {pt.Y:F1})",
                        ProposedImprovement = "Дотянуть трассу кнопкой «🧲 Дотянуть» или сверить по планшетам Администрации (М 1:500).",
                        HasCoordinates = true,
                        TargetX = pt.X,
                        TargetY = pt.Y,
                        ActionButtonTitle = "Показать тупик на схеме",
                        ActionCode = "ACCEPT_TEXT"
                    });
                    break;
                }
            }
        }
    



        
        private static void AuditAdminTabletsDiscrepancies(UnifiedProjectModel project)
        {
            var tabletNets = project.CadEntities
                .Where(e => e.LayerName.StartsWith("[Планшет_Адм]") && e.IsEngineeringNetwork && e.Points.Count >= 2)
                .ToList();

            var ourNets = project.CadEntities
                .Where(e => !e.LayerName.StartsWith("[Планшет_Адм]") && !e.IsProposedOptimization && e.IsEngineeringNetwork && e.Points.Count >= 2)
                .ToList();

            if (tabletNets.Count == 0 || ourNets.Count == 0) return;

            foreach (var tNet in tabletNets)
            {
                var mid = tNet.Points[tNet.Points.Count / 2];
                // Ищем ближайшую нашу сеть того же типа
                var nearestOur = ourNets
                    .Where(o => o.NetworkType == tNet.NetworkType || MapNetworkToSixProfile(o.NetworkType) == MapNetworkToSixProfile(tNet.NetworkType))
                    .Select(o => new { Net = o, Dist = MinDistanceToPolylineSegments(mid, o.Points) })
                    .OrderBy(x => x.Dist)
                    .FirstOrDefault();

                if (nearestOur == null || nearestOur.Dist > 5.0)
                {
                    project.AuditResults.Add(new AuditIssueAndImprovement
                    {
                        Severity = IssueSeverity.Critical,
                        Category = IssueCategory.BalanceHoldersAndTu,
                        BalanceHolderTag = MapNetworkToSixProfile(tNet.NetworkType),
                        Location = $"Планшет Администрации ({mid.X:F1}; {mid.Y:F1})",
                        NormativeReference = "СП 47.13330.2016 / Дежурный планшет М 1:500",
                        ProblemDescription = $"Неучтённая сеть на планшете Администрации: «{tNet.NetworkType}» (владелец: {tNet.BalanceHolder}) отсутствует на вашей съёмке.",
                        WasValue = "Отсутствует на топоплане объекта",
                        ProposedImprovement = "Выполнить поиск/трассировку кабеля или шурфование перед земляными работами и нанести на сводный план.",
                        HasCoordinates = true,
                        TargetX = mid.X,
                        TargetY = mid.Y,
                        ActionButtonTitle = "Показать сеть с планшета",
                        ActionCode = "ACCEPT_TEXT"
                    });
                }
                else if (nearestOur.Dist > 0.6 && nearestOur.Dist <= 5.0)
                {
                    project.AuditResults.Add(new AuditIssueAndImprovement
                    {
                        Severity = IssueSeverity.Warning,
                        Category = IssueCategory.BalanceHoldersAndTu,
                        BalanceHolderTag = MapNetworkToSixProfile(tNet.NetworkType),
                        Location = $"Расхождение с планшетом ({mid.X:F1}; {mid.Y:F1})",
                        NormativeReference = "СП 47.13330.2016 (точность съёмки М 1:500 — 0,5 м)",
                        ProblemDescription = $"Сдвиг планового положения «{tNet.NetworkType}» между съёмкой и планшетом Администрации составляет {nearestOur.Dist:F2} м (> 0,5 м).",
                        WasValue = $"Смещение {nearestOur.Dist:F2} м",
                        ProposedImprovement = "Сверить исполнительную съёмку балансодержателя и уточнить ось трассы на стройгенплане.",
                        HasCoordinates = true,
                        TargetX = mid.X,
                        TargetY = mid.Y,
                        ActionButtonTitle = "Показать сдвиг на схеме",
                        ActionCode = "ACCEPT_TEXT"
                    });
                }
                else if (nearestOur.Net.BalanceHolder.Contains("Неизвест") && !tNet.BalanceHolder.Contains("Неизвест"))
                {
                    project.AuditResults.Add(new AuditIssueAndImprovement
                    {
                        Severity = IssueSeverity.Warning,
                        Category = IssueCategory.BalanceHoldersAndTu,
                        BalanceHolderTag = MapNetworkToSixProfile(tNet.NetworkType),
                        Location = $"Владелец на планшете ({mid.X:F1}; {mid.Y:F1})",
                        NormativeReference = "Реестр инженерных сетей Администрации",
                        ProblemDescription = $"На планшете Администрации указан балансодержатель «{tNet.BalanceHolder}», а на вашем чертеже владелец не подписан.",
                        WasValue = nearestOur.Net.BalanceHolder,
                        ProposedImprovement = $"Присвоить трассе владельца «{tNet.BalanceHolder}» и запросить ТУ.",
                        HasCoordinates = true,
                        TargetX = mid.X,
                        TargetY = mid.Y,
                        ActionButtonTitle = "Показать трассу на схеме",
                        ActionCode = "ACCEPT_TEXT"
                    });
                }
            }
        }

        private static double MinDistanceToPolylineSegments((double X, double Y) pt, IReadOnlyList<(double X, double Y)> poly)
        {
            if (poly.Count == 0) return double.MaxValue;
            if (poly.Count == 1) return Dist(pt, poly[0]);
            double minD = double.MaxValue;
            for (int i = 0; i < poly.Count - 1; i++)
            {
                double d = DistPointToSegment(pt.X, pt.Y, poly[i].X, poly[i].Y, poly[i + 1].X, poly[i + 1].Y);
                if (d < minD) minD = d;
            }
            return minD;
        }
        private static double DistPointToSegment(double px, double py, double x1, double y1, double x2, double y2)
        {
            double dx = x2 - x1;
            double dy = y2 - y1;
            double lenSq = dx * dx + dy * dy;
            if (lenSq < 1e-6) return Math.Sqrt((px - x1) * (px - x1) + (py - y1) * (py - y1));
            double t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / lenSq, 0.0, 1.0);
            double projX = x1 + t * dx;
            double projY = y1 + t * dy;
            return Math.Sqrt((px - projX) * (px - projX) + (py - projY) * (py - projY));
        }
        private static bool IsPointInsidePolygon((double X, double Y) pt, IReadOnlyList<(double X, double Y)> poly)
        {
            if (poly.Count < 3) return false;
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                if (((poly[i].Y > pt.Y) != (poly[j].Y > pt.Y)) &&
                (pt.X < (poly[j].X - poly[i].X) * (pt.Y - poly[i].Y) / (poly[j].Y - poly[i].Y + 1e-12) + poly[i].X))
                {
                    inside = !inside;
                }
            }
            return inside;
        }
        private static double Dist((double X, double Y) a, (double X, double Y) b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static void AuditBalanceHolders(UnifiedProjectModel project)
        {
            foreach (var bh in project.BalanceHolders)
            {
                var (cost, breakdown) = RelocationAndLetterEngine.CalculateRelocationCost(bh.RequestedMethod, bh.EstimatedLengthM);
                bh.CalculatedCostRub = cost;

                project.AuditResults.Add(new AuditIssueAndImprovement
                {
                    Severity = IssueSeverity.Warning,
                    Category = IssueCategory.BalanceHoldersAndTu,
                    BalanceHolderTag = MapNetworkToSixProfile($"{bh.OrganizationName} {bh.FacilityName} {bh.RequirementSummary}"),
                    Location = $"{bh.OrganizationName} — {bh.SourceFile}",
                    NormativeReference = "ТУ балансодержателя / СП 42.13330.2016",
                    ProblemDescription = $"Требования: {bh.RequirementSummary}. Расчётная стоимость переустройства ({bh.RequestedMethod}, {bh.EstimatedLengthM:F0} м): {cost:N2} руб.",
                    WasValue = bh.DocumentNumberAndDate,
                    ProposedImprovement = $"{breakdown} Сформировать ответное письмо со схемой трассировки.",
                    SourceFileName = bh.SourceFile,
                    SourcePageNumber = 1,
                    DocumentExcerpt = bh.RequirementSummary,
                    ActionButtonTitle = "Сформировать письмо-ответ (.docx)",
                    ActionCode = "GEN_LETTER"
                });
            }
        }

        private static void AuditContracts(UnifiedProjectModel project)
        {
            foreach (var risk in project.ContractRisks)
            {
                project.AuditResults.Add(new AuditIssueAndImprovement
                {
                    Severity = IssueSeverity.Warning,
                    Category = IssueCategory.ContractAndTender,
                    BalanceHolderTag = "Нормативы",
                    Location = risk.ClauseTitle,
                    NormativeReference = "44-ФЗ / Градостроительный кодекс РФ",
                    ProblemDescription = risk.RiskDescription,
                    WasValue = risk.SourceFile,
                    ProposedImprovement = risk.ProposedAction,
                    SourceFileName = risk.SourceFile,
                    SourcePageNumber = 1,
                    DocumentExcerpt = risk.RiskDescription,
                    ActionButtonTitle = "Включить в протокол рисков",
                    ActionCode = "ACCEPT_TEXT"
                });
            }
        }

        private static void AuditEstimatesAndVolumes(UnifiedProjectModel project)
        {
            // Арифметику смет проверяем построчно, но в ведомость пишем ОДНУ запись на смету:
            // иначе тысячи строк дают тысячи «замечаний» и забивают отчёт.
            var mismatchesByFile = new Dictionary<string, List<(string Code, string Name, string Detail)>>(StringComparer.OrdinalIgnoreCase);

            foreach (var est in project.EstimateItems)
            {
                if (est.Quantity <= 0 || est.UnitPrice <= 0 || est.TotalCost <= 0) continue;

                double calc = Math.Round(est.Quantity * est.UnitPrice, 2);
                if (Math.Abs(calc - est.TotalCost) <= 1.0) continue;

                string file = string.IsNullOrWhiteSpace(est.SourceFile) ? "Сметы" : est.SourceFile;
                if (!mismatchesByFile.TryGetValue(file, out var list))
                {
                    list = new List<(string, string, string)>();
                    mismatchesByFile[file] = list;
                }
                list.Add((est.Code, est.Name, $"{est.Quantity} × {est.UnitPrice} = {calc:N2}, указано {est.TotalCost:N2}"));
            }

            foreach (var kv in mismatchesByFile)
            {
                var rows = kv.Value;
                string examples = string.Join("; ", rows.Take(3).Select(r => $"поз. {r.Code} «{r.Name}»: {r.Detail}"));
                project.AuditResults.Add(new AuditIssueAndImprovement
                {
                    Severity = rows.Count == 1 ? IssueSeverity.Critical : IssueSeverity.Warning,
                    Category = IssueCategory.EstimatesAndVolumes,
                    BalanceHolderTag = "Нормативы",
                    Location = $"Смета «{kv.Key}» — расхождений: {rows.Count}",
                    NormativeReference = "Методика Минстроя РФ № 421/пр",
                    ProblemDescription = rows.Count == 1
                        ? $"Арифметическая ошибка в строке {examples}."
                        : $"В смете обнаружено {rows.Count} строк с арифметическими расхождениями (объём × цена ≠ стоимость). Примеры: {examples}.",
                    WasValue = $"{rows.Count} строк",
                    ProposedImprovement = "Пересчитать стоимость позиций и итоги сметы; проверить единицы измерения и округления.",
                    SourceFileName = kv.Key,
                    ActionButtonTitle = "Принять исправление сметы",
                    ActionCode = "ACCEPT_TEXT"
                });
            }
        }

        private static void AuditPosOddDemolitionAndNetworks(UnifiedProjectModel project)
        {
            var posChecks = PosOddDemolitionAuditEngine.RunAudit(project);
            foreach (var chk in posChecks)
            {
                if (chk.Status.StartsWith("🟢")) continue;
                project.AuditResults.Add(new AuditIssueAndImprovement
                {
                    Severity = chk.Status.StartsWith("🔴") ? IssueSeverity.Critical : IssueSeverity.Warning,
                    Category = IssueCategory.NormativesAndText,
                    BalanceHolderTag = "Нормативы",
                    Location = $"{chk.SectionCode}: {chk.CheckTitle}",
                    NormativeReference = chk.NormativeRef,
                    ProblemDescription = chk.Details,
                    WasValue = chk.SectionCode,
                    ProposedImprovement = $"Дополнить раздел {chk.SectionCode} в соответствии с {chk.NormativeRef}.",
                    ActionButtonTitle = "Внести в журнал правок",
                    ActionCode = "ACCEPT_TEXT"
                });
            }

            var (netChecks, _) = EngineeringNetworksAuditEngine.RunFullNetworksAndRoadAudit(project);
            foreach (var nc in netChecks)
            {
                if (nc.Status.StartsWith("🟢")) continue;
                project.AuditResults.Add(new AuditIssueAndImprovement
                {
                    Severity = nc.Status.StartsWith("🔴") ? IssueSeverity.Critical : IssueSeverity.Warning,
                    Category = IssueCategory.HydraulicsAndStormDrain,
                    BalanceHolderTag = nc.SectionCode.Contains("ЛК") ? "Канализация" : "Нормативы",
                    Location = $"{nc.SectionCode}: {nc.CheckTitle}",
                    NormativeReference = nc.NormativeRef,
                    ProblemDescription = nc.Details,
                    WasValue = nc.SectionCode,
                    ProposedImprovement = $"Устранить несоответствие по {nc.NormativeRef}.",
                    ActionButtonTitle = "Внести в журнал правок",
                    ActionCode = "ACCEPT_TEXT"
                });
            }
        }

        private static void AuditReportTextAndNormatives(UnifiedProjectModel project, NormativeDatabase normDb)
        {
            foreach (var sec in project.ReportSections)
            {
                string text = sec.RawText;
                if (string.IsNullOrWhiteSpace(text)) continue;
                foreach (var rule in normDb.Rules.Where(r => r.Status.Equals("Отменён", StringComparison.OrdinalIgnoreCase)))
                {
                    int idx = text.IndexOf(rule.Code, StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        int lookBehindStart = Math.Max(0, idx - 120);
                        string prefix = text.Substring(lookBehindStart, idx - lookBehindStart);
                        if (prefix.Contains("СП ", StringComparison.OrdinalIgnoreCase) && prefix.Contains("("))
                            continue;
                        int start = Math.Max(0, idx - 110);
                        int len = Math.Min(text.Length - start, 300);
                        string excerpt = Regex.Replace(text.Substring(start, len), @"\s+", " ").Trim();
                        project.AuditResults.Add(new AuditIssueAndImprovement
                        {
                            Severity = IssueSeverity.Critical,
                            Category = IssueCategory.NormativesAndText,
                            BalanceHolderTag = "Нормативы",
                            Location = $"{sec.SourceFile} — {sec.Title}",
                            NormativeReference = $"{rule.Code} → {rule.ReplacementOrNote}",
                            ProblemDescription = $"Обнаружена самостоятельная ссылка на отменённый норматив: {rule.Code} ({rule.Title}).",
                            WasValue = rule.Code,
                            ProposedImprovement = rule.ReplacementOrNote,
                            SourceFileName = sec.SourceFile,
                            SourcePageNumber = sec.PageOrSectionNumber,
                            DocumentExcerpt = $"БЫЛО: {rule.Code}\nСТАЛО: {rule.ReplacementOrNote}\n\nЦитата из текста:\n...{excerpt}...",
                            ActionButtonTitle = "Принять замену норматива",
                            ActionCode = "ACCEPT_TEXT"
                        });
                    }
                }
            }
        }
    }
}
