using Screen.Core;

namespace Screen.App;

/// <summary>Recording choices survive cancellation. Only the actual GIF session is silent.</summary>
internal sealed class RecordingPanelSettings
{
    private readonly JsonSettingsStore _store;
    private RecordingProfile _saved;

    public RecordingPanelSettings(JsonSettingsStore store)
    {
        _store = store;
        _saved = Choices = store.Load().Recording;
    }

    public RecordingProfile Choices { get; private set; }

    public void Change(RecordingProfile choices)
    {
        // Keep the user's choice for this session even if the disk write fails.
        // A later click retries all edits since the last successful save.
        Choices = choices;
        if (choices == _saved)
            return;

        var merged = choices;
        _store.Update(latest =>
        {
            merged = MergeChanges(latest.Recording, _saved, choices);
            latest.Recording = merged;
        });
        _saved = Choices = merged;
    }

    public RecordingSelection CreateSelection(PixelRect region) =>
        new(region, Choices.ShowCursor, Choices.ShowClickEffects,
            Choices.Format == RecordingExportFormat.Mp4 && Choices.RecordSystemAudio,
            Choices.Format == RecordingExportFormat.Mp4 && Choices.RecordMicrophone,
            Choices.Format);

    // The settings dialog and the overlay can be open together. Only apply
    // edits made by this writer, including during a debounced dialog save.
    internal static RecordingProfile MergeChanges(RecordingProfile latest, RecordingProfile original, RecordingProfile edits) =>
        latest with
        {
            Format = original.Format != edits.Format ? edits.Format : latest.Format,
            FrameRate = original.FrameRate != edits.FrameRate ? edits.FrameRate : latest.FrameRate,
            Quality = original.Quality != edits.Quality ? edits.Quality : latest.Quality,
            ShowCursor = original.ShowCursor != edits.ShowCursor ? edits.ShowCursor : latest.ShowCursor,
            ShowClickEffects = original.ShowClickEffects != edits.ShowClickEffects ? edits.ShowClickEffects : latest.ShowClickEffects,
            RecordSystemAudio = original.RecordSystemAudio != edits.RecordSystemAudio ? edits.RecordSystemAudio : latest.RecordSystemAudio,
            RecordMicrophone = original.RecordMicrophone != edits.RecordMicrophone ? edits.RecordMicrophone : latest.RecordMicrophone
        };
}
