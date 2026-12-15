namespace FrankenPlan
{
    /// <summary>
    /// Legacy ScanMergeCAD trial guard disabled: licensing is now shared with ExpertNormCAD.
    /// </summary>
    public static class DemoTrialGuard
    {
        public const bool IsDemoEdition = false;
        public static bool CheckAndActivateTrial() => LicenseManager.IsActivated;
        public static string GetRemainingTimeLabel() => string.Empty;
    }
}
