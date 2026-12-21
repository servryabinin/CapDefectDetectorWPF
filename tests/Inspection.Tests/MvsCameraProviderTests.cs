using Inspection.Camera.Mvs;
using Xunit;

namespace Inspection.Tests;

public sealed class MvsCameraProviderTests
{
    [Theory]
    [InlineData("RGB24")]
    [InlineData("Mono8")]
    public void MissingFrameFoldersAreReportedBeforeOpeningTheVirtualDevice(string format)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string serial = "Vir12345678";
            var camera = root.CreateSubdirectory(serial);
            File.WriteAllText(Path.Combine(camera.FullName, "test_regfile.dat"), "test");

            var error = Assert.Throws<InvalidOperationException>(() =>
                MvsCameraProvider.CheckVirtualCameraFolders(root.FullName, serial));
            Assert.Contains(camera.FullName, error.Message);
            Assert.Empty(camera.GetDirectories());

            camera.CreateSubdirectory(format);
            MvsCameraProvider.CheckVirtualCameraFolders(root.FullName, serial);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void DisposedProviderCannotReinitializeSdk()
    {
        var provider = new MvsCameraProvider();
        provider.Dispose();
        provider.Dispose();
        Assert.Throws<ObjectDisposedException>(() => provider.Discover());
        Assert.Throws<ObjectDisposedException>(() => provider.Open(new("Test", "Test", "Vir1", "GigE", "")));
    }
}
