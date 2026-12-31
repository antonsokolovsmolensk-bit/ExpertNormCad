namespace ExpertNormCAD;

public partial class MainWindow
{
    private void BtnOpenShared3DCloud_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        PlyPointCloudViewerWindow.OpenShared(this, "Аудит / цифровая карта");
        PlyPointCloudViewerWindow.SyncSharedOrientation(_yaw3D, _pitch3D);
    }

    private void BtnReplanPooledBlocks_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var window = new Hce600PooledReplanWindow { Owner = this };
        window.ShowDialog();
    }

    private void BtnForceRebuildNeedsReview_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var window = new Hce600ForceRebuildWindow { Owner = this };
        window.ShowDialog();
    }
}
