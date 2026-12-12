using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ExpertNormCAD.Core;
using System;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    public static class RelocationAndLetterEngine
    {
        public static (double CostRub, string Breakdown) CalculateRelocationCost(
            string method,
            double lengthMeters,
            double diameterMm = 110)
        {
            double len = Math.Max(1.0, lengthMeters);
            string m = (method ?? string.Empty).ToLowerInvariant();

            double unitRate;
            string workName;

            if (m.Contains("воздух") || m.Contains("опор") || m.Contains("вл"))
            {
                unitRate = 3850.0;
                workName = "Подвеска кабеля по опорам (воздушная линия, монтаж арматуры, натяжение)";
            }
            else if (m.Contains("гнб") || m.Contains("прокол") || m.Contains("футляр"))
            {
                unitRate = 18500.0;
                workName = "Закрытый переход методом ГНБ / устройство защитного стального футляра";
            }
            else if (m.Contains("канализац") || m.Contains("канал"))
            {
                unitRate = 9400.0;
                workName = "Прокладка в существующей/проектируемой кабельной канализации со смотровыми колодцами";
            }
            else if (m.Contains("электро") || m.Contains("кабел") || m.Contains("связ"))
            {
                unitRate = 6800.0;
                workName = "Прокладка кабельной линии в защитной трубе ПНД с сигнальной лентой";
            }
            else
            {
                unitRate = 11200.0;
                workName = "Земляные работы (траншея), песчаная подготовка, укладка трубы, обратная засыпка";
            }

            double diamCoeff = diameterMm > 200 ? 1.35 : 1.0;
            double total = Math.Round(len * unitRate * diamCoeff, 2);

            string breakdown = $"{workName}. Длина трассы: {len:F1} м, базовая расценка: {unitRate:N0} руб./м (коэф. диаметра {diamCoeff:F2}). Итого: {total:N2} руб.";
            return (total, breakdown);
        }

        public static void GenerateBalanceHolderResponseDocx(
            string outputPath,
            UnifiedProjectModel project,
            BalanceHolderRequirement req,
            NormativeDatabase normDb)
        {
            var (cost, breakdown) = CalculateRelocationCost(req.RequestedMethod, req.EstimatedLengthM);
            req.CalculatedCostRub = cost;

            string query = $"{req.OrganizationName} {req.FacilityName} {req.RequirementSummary}".ToLowerInvariant();
            var matchedOrg = normDb.Organizations.FirstOrDefault(o =>
                (query.Contains("тепло") && o.NetworkProfile.ToLowerInvariant().Contains("тепло")) ||
                (query.Contains("освещ") && o.NetworkProfile.ToLowerInvariant().Contains("освещ")) ||
                (query.Contains("владсвет") && o.OrganizationName.ToLowerInvariant().Contains("владсвет")) ||
                (query.Contains("ростелеком") && o.OrganizationName.ToLowerInvariant().Contains("ростелеком")) ||
                (query.Contains("водоканал") && o.OrganizationName.ToLowerInvariant().Contains("водоканал")) ||
                (query.Contains("кнс") && o.NetworkProfile.ToLowerInvariant().Contains("кнс")));

            string recipientBlock = matchedOrg != null
                ? $"{matchedOrg.HeadPosition}\n{matchedOrg.OrganizationName}\n({matchedOrg.DepartmentName})\n{matchedOrg.HeadFullName}"
                : $"Руководителю {req.OrganizationName}";

            string senderName = project.SenderHeader.IsExtractedFromDocs
                ? project.SenderHeader.CompanyName
                : "ООО «Интеркарто»";

            string senderRequisites = project.SenderHeader.IsExtractedFromDocs
                ? project.SenderHeader.RequisitesLine
                : "214031, г. Смоленск, ул. Смольянинова, д. 11г, пом. 2, оф. 25\nИНН 6732122054 | КПП 673201001 | ОГРН 1166733055675\nр/с 40702810500000016849 в АО «Райффайзенбанк» г. Москва, БИК 044525700\nтел. (4812) 268 679 | моб. (920) 322 74 95 | info@interkarto.ru";

            using var wordDoc = WordprocessingDocument.Create(outputPath, WordprocessingDocumentType.Document);
            var mainPart = wordDoc.AddMainDocumentPart();
            mainPart.Document = new Document();
            var body = mainPart.Document.AppendChild(new Body());

            // Фирменный угловой бланк-штамп организации
            AddPara(body, senderName, true, "1E3A8A", "26", JustificationValues.Right);
            foreach (var reqLine in senderRequisites.Split('\n'))
            {
                AddPara(body, reqLine, false, "4B5563", "16", JustificationValues.Right);
            }

            // Исходящий номер и ссылка на входящий (На № ... от ...)
            AddPara(body, $"Исх. № _________ от {DateTime.Now:dd.MM.yyyy} г.", true, "111827", "20", JustificationValues.Left);
            AddPara(body, req.IncomingRefNumberAndDate, false, "111827", "20", JustificationValues.Left);

            // Блок адресата (Кому)
            foreach (var line in recipientBlock.Split('\n'))
            {
                AddPara(body, line, true, "111827", "22", JustificationValues.Right);
            }
            AddPara(body, $"Объект: {project.ProjectName} ({req.FacilityName})", false, "374151", "20", JustificationValues.Right);

            AddPara(body, "О технических решениях и стоимости переустройства сетей", true, "1E3A8A", "24", JustificationValues.Center);

            AddPara(body,
                $"В ответ на Ваше обращение / Технические условия ({req.DocumentNumberAndDate}) по объекту «{req.FacilityName}» сообщаем следующее.",
                false, "111827", "22", JustificationValues.Both);

            AddPara(body,
                $"1. Рассмотрено требование балансодержателя: {req.RequirementSummary}.",
                false, "111827", "22", JustificationValues.Both);

            AddPara(body,
                $"2. Проектной группой выполнена трассировка варианта переустройства ({req.RequestedMethod}) протяжённостью {req.EstimatedLengthM:F1} м с соблюдением нормативных отступов и углов пересечения с проезжей частью 90° согласно СП 42.13330.2016, СП 18.13330.2019 и местным требованиям ({project.Region}).",
                false, "111827", "22", JustificationValues.Both);

            AddPara(body,
                $"3. Предварительный сметный расчёт стоимости выполнения указанных работ составляет {cost:N2} руб. (в т.ч. {breakdown}).",
                true, "065F46", "22", JustificationValues.Both);

            AddPara(body,
                "Предлагаем согласовать прилагаемую схему трассировки (чертеж на слое ПРОЕКТ_ОПТИМИЗАЦИЯ_90_ГОСТ) и объём финансирования переустройства сетей в рамках реализации проекта.",
                false, "111827", "22", JustificationValues.Both);

            AddPara(body, "Приложение: 1. Схема трассировки переустройства сетей — на 1 л.\n2. Локальный расчёт стоимости работ — на 1 л.", false, "374151", "20", JustificationValues.Left);
            AddPara(body, "С уважением,\nГИП                                                                                                   С.В. Рогаль", true, "111827", "22", JustificationValues.Left);
            AddPara(body, "Исп. Хамитова Елена Константиновна, тел. (4812) 26-86-79 доб. 66", false, "4B5563", "18", JustificationValues.Left);

            mainPart.Document.Save();
        }

        private static void AddPara(
            Body body,
            string text,
            bool bold,
            string hexColor,
            string fontSizeHalfPts,
            JustificationValues align)
        {
            var p = body.AppendChild(new Paragraph());
            var pPr = p.AppendChild(new ParagraphProperties());
            pPr.AppendChild(new Justification { Val = align });

            var r = p.AppendChild(new Run());
            var rp = r.AppendChild(new RunProperties());
            if (bold) rp.AppendChild(new Bold());
            rp.AppendChild(new Color { Val = hexColor });
            rp.AppendChild(new FontSize { Val = fontSizeHalfPts });
            r.AppendChild(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
        }
    }
}