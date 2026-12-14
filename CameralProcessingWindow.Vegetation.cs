using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using System;
using System.Linq;
using System.Windows;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private bool _geometryPickMode;
        private bool _geometryJournalChanged;

        private void EnsureGeometryFlightJournal()
        {
            AddGeometryFlightJournal(
                "ЭкспертНормКАД / Спутниковая геометрия — исходное требование (историческая запись)",
                "Получать CAD-геометрию по цветовым заливкам спутникового изображения; сохранять отдельные классы (трава, деревья, здания и прочее), не соединять разные классы.",
                "На момент первичной записи требование было зафиксировано в бортовом журнале проекта.",
                "На тот момент требовалась прямая сегментация растра по цвету; доступный инструмент выбора работал только с уже имеющимися векторными контурами. См. следующую запись: растровые проходы и маска шума восстановлены в коде; требуется проверка.",
                "⚪ Историческое состояние");

            AddGeometryFlightJournal(
                "ЭкспертНормКАД / Выделение геометрии — итерация 1",
                "Сделать отдельный инструмент выбора уже залитой геометрии.",
                "Реализован режим «Выделить геометрию»: выбор существующего контура растительности щелчком внутри заливки; Esc отменяет режим.",
                "Пока выбираются только существующие векторные контуры растительности, а не произвольные цветные пиксельные области.",
                "🟢 Реализовано частично");

            AddGeometryFlightJournal(
                "ЭкспертНормКАД / Очистка и замыкание — итерация 1",
                "Убирать мелкие внутренние дефекты и получать чистую замкнутую геометрию.",
                "Реализован инструмент «Очистить и замкнуть»: фильтр мелких фрагментов 5 м², заполнение внутренних отверстий менее 5 м², попытка заменить короткие вогнутые дефекты прямой хордой до 10 м. Исходный контур сохраняется.",
                "Алгоритм требует проверки на реальных скриншотах и диагностических выгрузках; это не универсальный растровый векторизатор.",
                "🟢 Реализовано; требуется полевая проверка");

            AddGeometryFlightJournal(
                "ЭкспертНормКАД / Сборка Windows — 14.12.2026",
                "Собрать Windows-версию с инструментами геометрии и бортовым журналом.",
                "GitHub Actions: сборка и публикация self-contained win-x64 пакета прошли успешно; проверенный коммит 17a6d3d, run 49288771007.",
                "Установить тестовую сборку, проверить кнопки на реальном спутниковом снимке и приложить диагностический скриншот; CI не заменяет визуальную проверку.",
                "🟢 Сборка успешна; ожидает проверки в программе");

            AddGeometryFlightJournal(
                "ЭкспертНормКАД / Проверка тестовой сборки 17a6d3db",
                "Собрать автономную Windows-версию после изменений инструментов геометрии и бортового журнала.",
                "GitHub Actions: Restore, Build, Publish self-contained Windows package и Upload downloadable test package завершились успешно 14.12.2026. Артефакт: ExpertNormCAD-TestBuild-win-x64.",
                "Это тестовая сборка ветки feature/vegetation-boundaries-and-passes; перед включением в main требуется проверка на реальных диагностических данных и скриншотах.",
                "🟢 Сборка успешна; ожидает пользовательской проверки");

            AddGeometryFlightJournal(
                "ЭкспертНормКАД / Цветовая сегментация и маска шума — историческая запись",
                "Разделять цветовые классы, выбирать фрагмент/группу/класс, подсвечивать результат и обратимо исключать подтверждённый шум.",
                "Требования описаны в Issue #20.",
                "На момент первичной фиксации цветовая сегментация и обратимая маска шума ещё не были реализованы. См. новую запись о восстановленном первом/втором проходе, очереди контуров и подтверждении 2D.",
                "⚪ Историческое состояние");

            AddGeometryFlightJournal(
                "ЭкспертНормКАД / Восстановление панели Спутник 2D и DTM/DSM",
                "Сохранить полный рабочий набор: обвести и скачать область, проверить Z21–Z23, пошаговый помощник, отмена этапа, первый/второй проход, пометки шума, очередь контуров, ручная дорисовка и подтверждение 2D/зелени; отдельно строить DTM и верхнюю DSM.",
                "Восстановлена полная основа из feature/cmm-integrated-dtm-dsm; интегрированы отдельные инструменты геометрии растительности и раздельные CAD-слои травы, деревьев, кустарника и неопределённой зелени.",
                "Ожидает успешной Windows-сборки и проверки в установленной программе на реальном проекте. Не считать пользовательскую проверку выполненной до запуска и осмотра всех вкладок.",
                "🟡 Восстановлено в коде; сборка и проверка ожидаются");

            AddGeometryFlightJournal(
                "Спутник 2D / цветовая сегментация и проходы — восстановленная реализация",
                "Разделять спутниковый растр по цветовым областям, строить временные контуры, исключать только подтверждённый оператором шум и отдельно проверять кандидатов второго прохода.",
                "Восстановлен первый проход Lab/K-means с обучением цветовых центров на выборке и классификацией исходных пикселей; второй проход строит отдельные кандидаты с маской ручных исключений и предварительных GREEN_LIKE зон. Есть очередь контуров, ручная дорисовка, подтверждение 2D и отдельный поиск зелени.",
                "Это цветовая сегментация, а не семантически обученная модель зданий/дорог/деревьев. Проверить на диагностическом снимке: не склеиваются разные классы, не теряются самостоятельные массивы, шум исключается обратимо.",
                "🟡 Реализовано в коде; требуется проверка на данных проекта");

            AddGeometryFlightJournal(
                "DTM / DSM — восстановление поверхности",
                "Строить отдельную наземную поверхность DTM и верхнюю поверхность DSM, проверять классы Ground / AboveGround и отображать поверхность в 3D.",
                "Восстановлены окно Surface Workspace, движок DsmDtmEngine, классификация точек и переключение отображения DTM/DSM; расчёты проектирования используют DTM.",
                "Проверить на реальном облаке XYZ, что крыши/кроны попадают в DSM, грунт — в DTM, а исходные точки и CAD-геометрия не изменяются.",
                "🟡 Реализовано в коде; требуется проверка на данных проекта");

            if (_geometryJournalChanged)
            {
                _geometryJournalChanged = false;
                _onProjectUpdated?.Invoke();
            }
        }

        private void AddGeometryFlightJournal(string section, string goal, string result, string nextStep, string status)
        {
            if (_project.RevisionLog.Any(x => string.Equals(x.SectionOrNode, section, StringComparison.OrdinalIgnoreCase)))
                return;

            int nextNumber = _project.RevisionLog.Count == 0 ? 1 : _project.RevisionLog.Max(x => x.RevisionNumber) + 1;
            _project.RevisionLog.Add(new ProjectRevisionEntry
            {
                RevisionNumber = nextNumber,
                Timestamp = DateTime.Now,
                SectionOrNode = section,
                BeforeValue = goal,
                AfterValue = result,
                Reason = nextStep,
                Status = status
            });
            SessionBlackBoxLogger.Log("Бортовой журнал", $"{section}: {status}. {result}");
            _geometryJournalChanged = true;
        }

        private void RecordGeometryFlightJournal(string section, string goal, string result, string nextStep, string status)
        {
            int nextNumber = _project.RevisionLog.Count == 0 ? 1 : _project.RevisionLog.Max(x => x.RevisionNumber) + 1;
            _project.RevisionLog.Add(new ProjectRevisionEntry
            {
                RevisionNumber = nextNumber,
                Timestamp = DateTime.Now,
                SectionOrNode = section,
                BeforeValue = goal,
                AfterValue = result,
                Reason = nextStep,
                Status = status
            });
            SessionBlackBoxLogger.Log("Бортовой журнал", $"{section}: {status}. {result}");
            _onProjectUpdated?.Invoke();
        }

        private void BtnSelectGeometry_Click(object sender, RoutedEventArgs e)
        {
            _geometryPickMode = !_geometryPickMode;
            TxtCameralStatus.Text = _geometryPickMode
                ? "Выделение геометрии: щёлкните ЛКМ ВНУТРИ залитого контура растительности. Esc — отмена."
                : "Выделение геометрии выключено.";
        }

        private void BtnBuildSelectedGeometry_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEnt == null || !IsVegetationSourceContour(_selectedEnt))
            {
                RecordGeometryFlightJournal("Выделение геометрии", "Выбрать залитую область растительности щелчком внутри неё.",
                    "Обработка не запущена: подходящий контур не выбран.", "Включить выбор и щёлкнуть внутри существующего векторного контура растительности.",
                    "🟡 Ожидает выбора");
                MessageBox.Show("Сначала включите «Выделить геометрию» и щёлкните внутри залитого контура растительности.",
                    "Очистить и замкнуть", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                var result = VegetationBoundaryEngine.Build(new[] { _selectedEnt }, new VegetationBoundaryEngine.Settings
                {
                    MinimumDetachedAreaSquareMeters = 5.0,
                    PreserveSmallDetachedAsReview = true,
                    MainMassAreaSquareMeters = 50.0,
                    MinimumInternalFragmentAreaSquareMeters = 5.0,
                    MaximumBoundaryRepairMeters = 10.0,
                    SimplificationToleranceMeters = 0.03
                });
                if (result.Boundaries.Count == 0)
                {
                    RecordGeometryFlightJournal("Очистить и замкнуть / выбранный контур",
                        "Построить очищенную замкнутую геометрию из выбранного контура.",
                        "Готовые границы не получены: " + result.Message,
                        "Проверить исходную заливку, площадь и форму контура.",
                        "🟡 Не получен результат");
                    MessageBox.Show(result.Message, "Очистить и замкнуть", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                PushCameralUndoState("Очистка и замыкание выбранной геометрии");
                _project.CadEntities.AddRange(result.Boundaries);
                RecordGeometryFlightJournal("Очистить и замкнуть / выбранный контур",
                    "Построить очищенную замкнутую геометрию из выбранного контура.",
                    $"Создано производных замкнутых контуров: {result.Boundaries.Count}. {result.Message}",
                    "Проверить результат на спутниковом снимке; исходная геометрия оставлена.",
                    "🟢 Выполнено; требуется визуальная проверка");
                _project.RebuildLayerStatesFromEntities();
                _sceneCacheDirty = true;
                CameralCanvas?.InvalidateVisual();
                _onProjectUpdated?.Invoke();
                TxtCameralStatus.Text = result.Message;
            }
            catch (Exception ex)
            {
                RecordGeometryFlightJournal("Очистить и замкнуть / ошибка",
                    "Обработать выбранную геометрию без потери исходника.",
                    "Ошибка обработки: " + ex.Message,
                    "Разобрать исключение по диагностическому отчёту; исходный контур сохранён.",
                    "🔴 Ошибка");
                MessageBox.Show("Не удалось обработать выбранную геометрию. Исходный контур сохранён.\n\n" + ex.Message,
                    "Ошибка обработки", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Explicit final operation after raster/vector passes. Only already identified vegetation
        /// contours are consumed; unrelated buildings, roads and other CAD geometry are untouched.
        /// </summary>
        private void BtnBuildVegetationBoundaries_Click(object sender, RoutedEventArgs e)
        {
            // Protected results are never fed back as fresh input on a later pass.
            var candidates = _project.CadEntities
                .Where(IsVegetationSourceContour)
                .Where(e => !VegetationBoundaryEngine.IsProtectedVegetation(e))
                .ToList();

            if (candidates.Count == 0)
            {
                RecordGeometryFlightJournal("Сформировать зелень / нет входных данных",
                    "Построить итоговые контуры зелёных массивов.",
                    "Операция не выполнена: входные векторные контуры растительности не найдены.",
                    "Сначала выполнить проходы классификации и получить контуры в слоях растительности/зелени.",
                    "🟡 Ожидает входной геометрии");
                MessageBox.Show(
                    "Не найдены входные контуры растительности. Сначала выполните проходы обработки и убедитесь, что их результат записан в слой «Растительность» / «Зелень».",
                    "Формирование зелени", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                var result = VegetationBoundaryEngine.Build(candidates,
                    new VegetationBoundaryEngine.Settings
                    {
                        MinimumDetachedAreaSquareMeters = 5.0,
                        PreserveSmallDetachedAsReview = true,
                        MainMassAreaSquareMeters = 50.0,
                        MinimumInternalFragmentAreaSquareMeters = 5.0,
                        MaximumBoundaryRepairMeters = 10.0,
                        SimplificationToleranceMeters = 0.03
                    });

                if (result.Boundaries.Count == 0)
                {
                    MessageBox.Show(result.Message, "Формирование зелени", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                PushCameralUndoState("Формирование внешних границ зелени");

                // Re-running the operation replaces only its own derived layers.
                _project.CadEntities.RemoveAll(e =>
                    e.LayerName.StartsWith("Спутник_Зелень_", StringComparison.OrdinalIgnoreCase));

                _project.CadEntities.AddRange(result.Boundaries);
                RecordGeometryFlightJournal("Сформировать зелень / пакетная обработка",
                    "Сформировать отдельные замкнутые контуры зелёных массивов по классам.",
                    $"Входных контуров: {result.InputContours}; создано итоговых: {result.OutputContours}. {result.Message}",
                    "Проверить разделение травы/деревьев и корректность границ на скриншоте.",
                    "🟢 Выполнено; требуется визуальная проверка");
                _project.RebuildLayerStatesFromEntities();
                _sceneCacheDirty = true;
                CameralCanvas?.InvalidateVisual();
                _onProjectUpdated?.Invoke();

                MessageBox.Show(result.Message, "Формирование зелени — готово",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось сформировать границы зелени. Исходные контуры не изменены.\n\n" + ex.Message,
                    "Ошибка формирования зелени", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static bool IsVegetationSourceContour(CadPolylineEntity entity)
        {
            string tag = entity.LayerName + " " + entity.Material + " " + entity.NetworkType + " " + entity.BlockName;
            return tag.Contains("раститель", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("зелень", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("vegetation", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("green", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("grass", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("tree", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("shrub", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("газон", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("дерев", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("кустар", StringComparison.OrdinalIgnoreCase);
        }
    }
}
