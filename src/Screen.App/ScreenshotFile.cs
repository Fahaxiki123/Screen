using System.Windows;
using Microsoft.Win32;
using Screen.Core;

namespace Screen.App;

internal static class ScreenshotFile
{
    public static string InitialDirectory(JsonSettingsStore store)
    {
        try
        {
            var directory = store.Load().SaveDirectory;
            if (Directory.Exists(directory))
                return directory;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SimpleLogger.LogWarning($"Could not read the last screenshot directory: {error.Message}");
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
    }

    internal static string SuggestedName(string directory, DateTime? timestamp = null)
    {
        var stem = $"Screenshot-{timestamp ?? DateTime.Now:yyyyMMdd-HHmmss}";
        var name = stem + ".png";
        for (int copy = 2; File.Exists(Path.Combine(directory, name)); copy++)
            name = $"{stem}-{copy}.png";
        return name;
    }

    public static string? PickPath(Window? owner, JsonSettingsStore store, string label)
    {
        var directory = InitialDirectory(store);
        var dialog = new SaveFileDialog
        {
            Title = $"保存{label}",
            Filter = "PNG 图片 (*.png)|*.png",
            DefaultExt = ".png",
            AddExtension = true,
            FileName = SuggestedName(directory),
            InitialDirectory = directory,
            RestoreDirectory = true
        };
        return (owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true ? dialog.FileName : null;
    }

    public static Task<string?> SavePngAndRememberDirectoryAsync(
        PixelBuffer image, string path, JsonSettingsStore store, string label = "截图") =>
        Task.Run(() => SavePngAndRememberDirectory(image, path, store, label));

    public static string? SavePngAndRememberDirectory(
        PixelBuffer image, string path, JsonSettingsStore store, string label = "截图")
    {
        BitmapUtilities.SavePng(image, path);
        // A successful export is final, even if the preferences file is locked.
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            store.Update(latest => latest.SaveDirectory = directory);
            return null;
        }
        catch (Exception exception)
        {
            SimpleLogger.LogError("Image saved but the last directory could not be updated", exception);
            return $"{label}已保存，无法记住保存目录";
        }
    }
}
