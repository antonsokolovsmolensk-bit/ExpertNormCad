namespace ExpertNormCAD;

public partial class MainWindow
{
    private void BtnOpenShared3DCloud_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        PlyPointCloudViewerWindow.OpenShared(this, "Аудит / цифровая карта");
    }
}
