namespace ExpertNormCAD;

public partial class CameralProcessingWindow
{
    private void BtnOpenShared3DCloud_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        PlyPointCloudViewerWindow.OpenShared(this, "Камеральная работа");
    }
}
