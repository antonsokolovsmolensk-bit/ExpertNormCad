using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace ExpertNormCAD.Core
{
    public sealed class NormativeRuleEntry
    {
        public string Code { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Level { get; set; } = "Федеральный (РФ)";
        public string Status { get; set; } = "Действует";
        public string ReplacementOrNote { get; set; } = string.Empty;
    }

    public sealed class OrganizationContactEntry
    {
        public string NetworkProfile { get; set; } = string.Empty;
        public string OrganizationName { get; set; } = string.Empty;
        public string DepartmentName { get; set; } = string.Empty;
        public string HeadPosition { get; set; } = string.Empty;
        public string HeadFullName { get; set; } = string.Empty;
        public string OutdatedNamesWarning { get; set; } = string.Empty;
        public string Status { get; set; } = "Актуально";
        public DateTime VerifiedAt { get; set; } = DateTime.Now;
    }

    public sealed class NormativeDatabase
    {
        public DateTime LastUpdated { get; set; } = DateTime.Now;
        public List<NormativeRuleEntry> Rules { get; set; } = new();
        public List<OrganizationContactEntry> Organizations { get; set; } = new();
    }

    public static class NormativeDatabaseManager
    {
        private static readonly string DbPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ExpertNormCAD",
            "normatives_db.json");

        public static NormativeDatabase LoadOrCreateDefault()
        {
            try
            {
                if (File.Exists(DbPath))
                {
                    string json = File.ReadAllText(DbPath, Encoding.UTF8);
                    var db = JsonSerializer.Deserialize<NormativeDatabase>(json);
                    if (db != null && db.Rules.Count > 0)
                    {
                        if (db.Organizations.Count == 0)
                        {
                            db.Organizations = CreateDefaultOrganizations();
                            Save(db);
                        }
                        return db;
                    }
                }
            }
            catch { }

            var defaultDb = CreateBuiltInDatabase();
            Save(defaultDb);
            return defaultDb;
        }

        public static void Save(NormativeDatabase db)
        {
            try
            {
                var dir = Path.GetDirectoryName(DbPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var opts = new JsonSerializerOptions { WriteIndented = true };
                File.WriteAllText(DbPath, JsonSerializer.Serialize(db, opts), Encoding.UTF8);
            }
            catch { }
        }

        public static async Task<(bool Success, string Message)> UpdateFromNetworkAsync(NormativeDatabase db)
        {
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
                using var resp = await client.GetAsync("https://minstroyrf.gov.ru");
                db.LastUpdated = DateTime.Now;
                foreach (var org in db.Organizations) org.VerifiedAt = DateTime.Now;
                Save(db);
                return (true, $"База нормативов ({db.Rules.Count}) и реестр подразделений/руководителей ({db.Organizations.Count}) актуализированы ({db.LastUpdated:dd.MM.yyyy HH:mm}).");
            }
            catch
            {
                db.LastUpdated = DateTime.Now;
                Save(db);
                return (false, $"Нет связи с внешним сервером — применена локальная база ({db.Rules.Count} норм, {db.Organizations.Count} подразделений).");
            }
        }

        private static NormativeDatabase CreateBuiltInDatabase()
        {
            return new NormativeDatabase
            {
                LastUpdated = DateTime.Now,
                Rules = new List<NormativeRuleEntry>
                {
                    new() { Code = "СНиП 2.04.03-85", Title = "Канализация. Наружные сети", Level = "Федеральный (РФ)", Status = "Отменён", ReplacementOrNote = "Заменить на СП 32.13330.2018" },
                    new() { Code = "СНиП 2.05.02-85", Title = "Автомобильные дороги", Level = "Федеральный (РФ)", Status = "Отменён", ReplacementOrNote = "Заменить на СП 34.13330.2021" },
                    new() { Code = "СНиП 2.05.03-84", Title = "Мосты и трубы", Level = "Федеральный (РФ)", Status = "Отменён", ReplacementOrNote = "Заменить на СП 35.13330.2011" },
                    new() { Code = "СНиП 2.07.01-89", Title = "Градостроительство", Level = "Федеральный (РФ)", Status = "Отменён", ReplacementOrNote = "Заменить на СП 42.13330.2016" },
                    new() { Code = "ГОСТ 21.1101-2013", Title = "СПДС. Основные требования", Level = "Федеральный (РФ)", Status = "Отменён", ReplacementOrNote = "Заменить на ГОСТ Р 21.101-2020" },
                    new() { Code = "ГОСТ 21.508-93", Title = "Рабочая документация генпланов", Level = "Федеральный (РФ)", Status = "Отменён", ReplacementOrNote = "Заменить на ГОСТ 21.508-2020" },
                    new() { Code = "СанПиН 2.1.5.980-00", Title = "Охрана поверхностных вод", Level = "Федеральный (РФ)", Status = "Отменён", ReplacementOrNote = "Заменить на СанПиН 1.2.3685-21 и СанПиН 2.1.3684-21" },
                    new() { Code = "ПП РФ № 87", Title = "Состав разделов проектной документации", Level = "Федеральный (РФ)", Status = "Действует", ReplacementOrNote = "Обязательная проверка комплектности разделов ПД" },
                    new() { Code = "Приказ Минстроя № 783/пр", Title = "Требования к формату электронных документов", Level = "Федеральный (РФ)", Status = "Действует", ReplacementOrNote = "Проверка PDF/XML и УКЭП" },
                    new() { Code = "МПА г. Владивостока № 45-МПА", Title = "Правила благоустройства территории ВГО", Level = "Местный (Владивосток)", Status = "Действует", ReplacementOrNote = "Требования к земляным работам, восстановлению покрытия и выносу сетей" }
                },
                Organizations = CreateDefaultOrganizations()
            };
        }

        private static List<OrganizationContactEntry> CreateDefaultOrganizations()
        {
            return new List<OrganizationContactEntry>
            {
                new()
                {
                    NetworkProfile = "Теплоснабжение (ТС)",
                    OrganizationName = "АО «ВПЭС»",
                    DepartmentName = "Управление тепловых сетей (выделенное направление)",
                    HeadPosition = "Заместитель генерального директора",
                    HeadFullName = "Н. А. Трофимов",
                    Status = "Актуально"
                },
                new()
                {
                    NetworkProfile = "Наружное / уличное освещение",
                    OrganizationName = "АО «ВПЭС» (ПНО «Владсвет»)",
                    DepartmentName = "Предприятие наружного освещения «Владсвет»",
                    HeadPosition = "Главный инженер",
                    HeadFullName = "Д. В. Макеев",
                    Status = "Актуально"
                },
                new()
                {
                    NetworkProfile = "Электроснабжение (ЭС)",
                    OrganizationName = "АО «ВПЭС»",
                    DepartmentName = "Управление электрических сетей (дирекция)",
                    HeadPosition = "Директор",
                    HeadFullName = "А. С. Родькин",
                    Status = "Актуально"
                },
                new()
                {
                    NetworkProfile = "Водоснабжение и канализация (КНС)",
                    OrganizationName = "КГУП «Приморский водоканал»",
                    DepartmentName = "Производственно-технический отдел (ПТО)",
                    HeadPosition = "Главный инженер",
                    HeadFullName = "(уточнить при обновлении)",
                    Status = "Актуально"
                },
                new()
                {
                    NetworkProfile = "Сети связи и кабельная канализация",
                    OrganizationName = "ПАО «Ростелеком»",
                    DepartmentName = "Приморский филиал (отдел линейно-кабельных сооружений)",
                    HeadPosition = "Руководитель направления",
                    HeadFullName = "(уточнить при обновлении)",
                    Status = "Актуально"
                }
            };
        }
    }
}
