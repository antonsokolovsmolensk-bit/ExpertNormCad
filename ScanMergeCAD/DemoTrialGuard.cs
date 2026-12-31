namespace FrankenPlan
{
    /// <summary>Отдельный trial ScanMergeCAD отключён: действует только единая лицензия ExpertNormCAD.</summary>
    public static class DemoTrialGuard
    {
        public static bool IsDemoEdition => false;
        public static bool CheckAndActivateTrial() => LicenseManager.IsActivated;
    }
}
