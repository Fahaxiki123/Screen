using System.IO;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Screen.Core;

namespace Screen.App.Tests;

[TestClass]
public sealed class SettingsPersistenceTests
{
    private DirectoryInfo _directory = null!;
    private JsonSettingsStore _store = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Directory.CreateTempSubdirectory("Screen.Settings.Tests-");
        _store = new JsonSettingsStore(Path.Combine(_directory.FullName, "settings.json"));
    }

    [TestCleanup]
    public void Cleanup() => _directory.Delete(recursive: true);

    [TestMethod]
    public async Task ScreenshotFileNamesAvoidCollisionsAndSavingOnlyChangesTheDirectory()
    {
        var timestamp = new DateTime(2026, 12, 27, 8, 9, 10);
        var directory = _directory.FullName;
        var first = ScreenshotFile.SuggestedName(directory, timestamp);
        File.WriteAllText(Path.Combine(directory, first), "keep");
        var second = ScreenshotFile.SuggestedName(directory, timestamp);
        Assert.AreNotEqual(first, second);
        _store.Update(latest => latest.HotKey = "F4");
        var warning = await ScreenshotFile.SavePngAndRememberDirectoryAsync(
            new PixelBuffer([0, 0, 255, 255], 1, 1, 4), Path.Combine(directory, second), _store);
        Assert.IsNull(warning);
        Assert.AreEqual("keep", File.ReadAllText(Path.Combine(directory, first)));
        Assert.IsTrue(File.Exists(Path.Combine(directory, second)));
        Assert.AreEqual(directory, ScreenshotFile.InitialDirectory(_store));
        Assert.AreEqual("F4", _store.Load().HotKey);
    }

    [TestMethod]
    public void StartupUsesMigratedSnapshotWithoutLosingShortcutsOrRecordingOptions()
    {
        File.WriteAllText(_store.Path, """
            {"SchemaVersion":2,"HotKey":"F4","PreferScreenHotKeys":true,
             "Recording":{"RecordMicrophone":false,"FrameRate":60},"Translation":{"Provider":2}}
            """);
        var startup = StartupSettings.Read(_store);
        Assert.IsFalse(startup.LoadFailed);
        Assert.AreSame(_store, startup.Store);
        Assert.AreEqual("F4", startup.Settings.HotKey);
        Assert.IsTrue(startup.Settings.PreferScreenHotKeys);
        Assert.AreEqual(60, startup.Settings.Recording.FrameRate);
        Assert.IsFalse(startup.Settings.Recording.RecordMicrophone);
        Assert.AreEqual(TranslationProviderKind.Edge, startup.Settings.Translation.Provider);
        Assert.IsFalse(_store.TryMigrateLegacyDefaultProvider());
    }

    [TestMethod]
    public void StartupDoesNotOverwriteSettingsDuringAnExclusiveFileLock()
    {
        _store.Update(settings => settings.HotKey = "F4");
        using (var file = File.Open(_store.Path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var startup = StartupSettings.Read(_store);
            Assert.IsTrue(startup.LoadFailed);
        }
        Assert.AreEqual("F4", _store.Load().HotKey);
    }

    [TestMethod]
    public void RecordingChoicesSurviveCancellationAndReopeningAnOlderProfile()
    {
        File.WriteAllText(_store.Path, """
            {"Recording":{"RecordMicrophone":true,"ShowCursor":false,"FrameRate":60,"Quality":2}}
            """);
        var panel = new RecordingPanelSettings(_store);
        Assert.AreEqual(RecordingExportFormat.Mp4, panel.Choices.Format);
        panel.Change(panel.Choices with { RecordMicrophone = false });
        Assert.IsFalse(_store.Load().Recording.RecordMicrophone);
        panel.Change(panel.Choices with { RecordSystemAudio = false });
        panel.Change(panel.Choices with { ShowClickEffects = true });

        // No confirmation, recording or normal shutdown is needed to save.
        var reopened = new RecordingPanelSettings(new JsonSettingsStore(_store.Path));
        var selection = reopened.CreateSelection(new PixelRect(10, 20, 600, 400));
        Assert.IsFalse(selection.RecordMicrophone);
        Assert.IsFalse(selection.RecordSystemAudio);
        Assert.IsTrue(selection.ShowClickEffects);
        Assert.IsFalse(selection.ShowCursor);
        Assert.AreEqual(60, reopened.Choices.FrameRate);
        Assert.AreEqual(RecordingQuality.High, reopened.Choices.Quality);
    }

    [TestMethod]
    public void RecordingGifRemembersFormatWithoutMutingFutureMp4Sessions()
    {
        var panel = new RecordingPanelSettings(_store);
        panel.Change(panel.Choices with { RecordMicrophone = true });
        panel.Change(panel.Choices with { Format = RecordingExportFormat.Gif });

        var reopened = new RecordingPanelSettings(new JsonSettingsStore(_store.Path));
        var gif = reopened.CreateSelection(new PixelRect(0, 0, 600, 400));
        Assert.AreEqual(RecordingExportFormat.Gif, gif.Format);
        Assert.IsFalse(gif.RecordMicrophone);
        Assert.IsFalse(gif.RecordSystemAudio);
        reopened.Change(reopened.Choices with { Format = RecordingExportFormat.Mp4 });
        var mp4 = reopened.CreateSelection(gif.Region);
        Assert.IsTrue(mp4.RecordMicrophone);
        Assert.IsTrue(mp4.RecordSystemAudio);
        Assert.AreEqual(RecordingExportFormat.Mp4, _store.Load().Recording.Format);
    }

    [STATestMethod]
    public void RecordingPanelAndOpenSettingsDialogPreserveEachOthersEdits()
    {
        _store.Update(latest => latest.Recording = latest.Recording with { RecordMicrophone = true });
        using var settings = new SettingsViewModel(_store, new FakeCredentialStore(), _ => { });
        var panel = new RecordingPanelSettings(_store);
        settings.RecordingFrameRateIndex = 2;
        settings.RecordingShowCursor = false;
        panel.Change(panel.Choices with { RecordMicrophone = false });
        settings.SaveNow();
        Assert.IsFalse(_store.Load().Recording.RecordMicrophone);

        panel.Change(panel.Choices with { Format = RecordingExportFormat.Gif, ShowClickEffects = true });
        settings.RecordingQualityIndex = 2;
        settings.RefreshCapturePreferences();
        Assert.IsFalse(settings.RecordingMicrophone);
        Assert.IsTrue(settings.RecordingClickEffects);
        settings.SaveNow();
        Assert.IsFalse(settings.HasError, settings.StatusText);
        var saved = _store.Load().Recording;
        Assert.AreEqual(60, saved.FrameRate);
        Assert.AreEqual(RecordingQuality.High, saved.Quality);
        Assert.IsFalse(saved.ShowCursor);
        Assert.IsFalse(saved.RecordMicrophone);
        Assert.IsTrue(saved.ShowClickEffects);
        Assert.AreEqual(RecordingExportFormat.Gif, saved.Format);
    }

    [STATestMethod]
    public void UnrelatedSettingsSavesRespectTheLanguageChosenInTheCaptureOverlay()
    {
        using var settings = new SettingsViewModel(_store, new FakeCredentialStore(), _ => { });
        settings.RecordingShowCursor = false;
        _store.Update(s => s.Translation = s.Translation with { TargetLanguage = "日本語" });
        settings.SaveNow();
        Assert.AreEqual("日本語", _store.Load().Translation.TargetLanguage);
        Assert.AreEqual("日本語", settings.BuildTranslationProfile().TargetLanguage);
        _store.Update(s => s.Translation = s.Translation with { TargetLanguage = "Deutsch" });
        settings.RefreshCapturePreferences();
        Assert.AreEqual("Deutsch", settings.BuildTranslationProfile().TargetLanguage);

        settings.TargetLanguageIndex = Array.IndexOf(SettingsViewModel.TranslationLanguages(), "English");
        settings.RefreshCapturePreferences();
        settings.SaveNow();
        Assert.AreEqual("English", _store.Load().Translation.TargetLanguage);
        Assert.IsFalse(_store.Load().Recording.ShowCursor);
    }

    [TestMethod]
    public void RecordingSaveFailureKeepsMicrophoneOffForThisSessionAndRetriesOnNextEdit()
    {
        _store.Update(latest => latest.Recording = latest.Recording with { RecordMicrophone = true });
        var panel = new RecordingPanelSettings(_store);
        using (var locked = new FileStream(_store.Path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsExactly<IOException>(() => panel.Change(panel.Choices with { RecordMicrophone = false }));
        }
        Assert.IsFalse(panel.CreateSelection(new PixelRect(0, 0, 600, 400)).RecordMicrophone);
        panel.Change(panel.Choices with { ShowClickEffects = true });
        Assert.IsFalse(_store.Load().Recording.RecordMicrophone);
        Assert.IsTrue(_store.Load().Recording.ShowClickEffects);
    }

    [STATestMethod]
    public void UnrelatedSavesDoNotTouchTheWindowsLogonTask()
    {
        var changes = new List<bool>();
        using var settings = new SettingsViewModel(_store, new FakeCredentialStore(), changes.Add);
        settings.RecordingMicrophone = !settings.RecordingMicrophone;
        settings.SaveNow();
        var oldStartup = settings.StartWithWindows;
        settings.StartWithWindows = !oldStartup;
        settings.StartWithWindows = oldStartup;
        settings.SaveNow();
        Assert.AreEqual(0, changes.Count);
        settings.StartWithWindows = !oldStartup;
        settings.SaveNow();
        settings.RecordingShowCursor = !settings.RecordingShowCursor;
        settings.SaveNow();
        CollectionAssert.AreEqual(new[] { !oldStartup }, changes);
    }

    [STATestMethod]
    public void CredentialWriteFailureStaysVisibleAndRetriesOnlyTheFailedCredential()
    {
        var profile = _store.Load().Translation;
        var credentials = new FakeCredentialStore { FailOnceFor = profile.CredentialName };
        var startupUpdates = 0;
        using var settings = new SettingsViewModel(_store, credentials, _ => startupUpdates++);
        settings.StartWithWindows = !settings.StartWithWindows;
        settings.ApiKey = "test-main-key";
        settings.RacingBaseAddress = "https://race.example.test/v1";
        settings.RacingApiKey = "test-racing-key";
        settings.RecordingShowCursor = false;

        settings.SaveNow();

        Assert.IsTrue(settings.HasError);
        StringAssert.StartsWith(settings.StatusText, "凭据保存失败");
        Assert.IsFalse(_store.Load().Recording.ShowCursor);
        Assert.IsNull(credentials.Read(profile.CredentialName));
        Assert.AreEqual("test-racing-key", credentials.Read(profile.RacingCredentialName));

        // Let the actual autosave timer retry on the WPF dispatcher.
        var frame = new DispatcherFrame();
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(settings.StatusText) && !settings.HasError)
            {
                frame.Continue = false;
            }
        };
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timeout.Tick += (_, _) => frame.Continue = false;
        timeout.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timeout.Stop();
        }

        Assert.IsFalse(settings.HasError, settings.StatusText);
        StringAssert.StartsWith(settings.StatusText, "已自动保存");
        Assert.AreEqual("test-main-key", credentials.Read(profile.CredentialName));
        Assert.AreEqual(2, credentials.Attempts.Count(name => name == profile.CredentialName));
        Assert.AreEqual(1, credentials.Attempts.Count(name => name == profile.RacingCredentialName));
        Assert.AreEqual(3, credentials.Attempts.Count);
        Assert.AreEqual(1, startupUpdates);
        Assert.IsFalse(File.ReadAllText(_store.Path).Contains("test-main-key", StringComparison.Ordinal));
    }

    [STATestMethod]
    public void CredentialDeleteFailureRemainsPendingWithoutWritingOrdinarySettings()
    {
        var name = _store.Load().Translation.CredentialName;
        var credentials = new FakeCredentialStore();
        var scope = TranslationCredentialStore.EndpointScope(_store.Load().Translation.BaseAddress);
        credentials.Write(name, "test-existing-key", scope);
        credentials.FailOnceFor = name;
        using var settings = new SettingsViewModel(_store, credentials, _ => Assert.Fail("Credential-only edits must not update startup settings."));
        settings.ApiKey = string.Empty;

        settings.SaveNow();
        Assert.IsTrue(settings.HasError);
        StringAssert.StartsWith(settings.StatusText, "凭据保存失败");
        Assert.AreEqual("test-existing-key", credentials.Read(name));

        settings.SaveNow();
        Assert.IsFalse(settings.HasError);
        Assert.IsNull(credentials.Read(name));
        Assert.IsFalse(File.Exists(_store.Path));
    }

    [STATestMethod]
    public void InvalidOrdinarySettingsDoNotBlockCredentialSave()
    {
        var name = _store.Load().Translation.CredentialName;
        var credentials = new FakeCredentialStore();
        using var settings = new SettingsViewModel(_store, credentials, _ => Assert.Fail("Invalid settings must not be written."));
        settings.HotKey = "invalid";
        settings.ApiKey = "test-main-key";

        settings.SaveNow();

        Assert.IsTrue(settings.HasError);
        StringAssert.Contains(settings.StatusText, "截图快捷键格式无效");
        Assert.AreEqual("test-main-key", credentials.Read(name));
        Assert.IsFalse(File.Exists(_store.Path));
    }

    [STATestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TestConnectionOnlyUsesTheKeyForTheEditedAddress(bool racing)
    {
        var profile = SaveAiProfile();
        var credentials = new FakeCredentialStore();
        credentials.Write(profile.CredentialName, "old-main-key");
        credentials.Write(profile.RacingCredentialName, "old-racing-key");
        using var settings = new SettingsViewModel(_store, credentials, _ => { });

        if (racing)
        {
            settings.RacingBaseAddress = "https://new-race.example.test/v1";
            var draft = settings.BuildTranslationCredentials();
            Assert.AreEqual("old-main-key", draft.ApiKey);
            Assert.IsNull(draft.RacingApiKey);
            settings.RacingApiKey = "new-racing-key";
            Assert.AreEqual("new-racing-key", settings.BuildTranslationCredentials().RacingApiKey);
        }
        else
        {
            settings.BaseAddress = "https://new-main.example.test/v1";
            var draft = settings.BuildTranslationCredentials();
            Assert.IsNull(draft.ApiKey);
            Assert.AreEqual("old-racing-key", draft.RacingApiKey);
            settings.ApiKey = "new-main-key";
            Assert.AreEqual("new-main-key", settings.BuildTranslationCredentials().ApiKey);
        }
    }

    [STATestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AKeyDraftSurvivesAddressEditsButRequiresBindingBeforeUse(bool racing)
    {
        var credentials = new FakeCredentialStore();
        using var settings = new SettingsViewModel(_store, credentials, _ => { });
        settings.TranslationProviderIndex = 1;
        if (racing)
        {
            settings.EnableRacing = true;
            settings.RacingApiKey = "new-key";
            settings.SaveNow();
            settings.RacingBaseAddress = "https://example.test/v1";
            Assert.AreEqual("new-key", settings.RacingApiKey);
            Assert.IsTrue(settings.CanBindRacingApiKey);
            Assert.IsNull(settings.BuildTranslationCredentials().RacingApiKey);
        }
        else
        {
            settings.BaseAddress = "https://example.test";
            settings.ApiKey = "new-key";
            settings.BaseAddress += "/v1";
            Assert.AreEqual("new-key", settings.ApiKey);
            Assert.IsTrue(settings.CanBindApiKey);
            Assert.IsNull(settings.BuildTranslationCredentials().ApiKey);
        }

        var slot = racing ? TranslationProfile.RacingApiKeyCredentialName : TranslationProfile.ApiKeyCredentialName;
        settings.SaveNow();
        Assert.IsNull(credentials.Read(slot));
        settings.BindDraftKey(racing);
        settings.SaveNow();

        var saved = TranslationCredentialStore.ReadSaved(_store.Load().Translation, credentials);
        Assert.AreEqual("new-key", racing ? saved.RacingApiKey : saved.ApiKey);
        Assert.IsFalse(settings.HasError, settings.StatusText);
    }

    [STATestMethod]
    public void AddressEditInvalidatesDraftConfirmationWithoutErasingIt()
    {
        var credentials = new FakeCredentialStore();
        using var settings = new SettingsViewModel(_store, credentials, _ => { });
        settings.ApiKey = "draft-key";
        settings.BaseAddress = "https://example.test";
        settings.BindDraftKey(racing: false);
        Assert.AreEqual("draft-key", settings.BuildTranslationCredentials().ApiKey);

        settings.BaseAddress += "/v1";

        Assert.AreEqual("draft-key", settings.ApiKey);
        Assert.IsNull(settings.BuildTranslationCredentials().ApiKey);
        settings.SaveNow();
        Assert.IsNull(credentials.Read(TranslationProfile.ApiKeyCredentialName));
    }

    [STATestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AddressEditKeepsSessionInputAfterAutosaveWithoutRebindingIt(bool racing)
    {
        var credentials = new FakeCredentialStore();
        using var settings = new SettingsViewModel(_store, credentials, _ => { });
        settings.TranslationProviderIndex = 1;
        settings.EnableRacing = true;
        if (racing)
        {
            settings.RacingBaseAddress = "https://example.test";
            settings.RacingApiKey = "session-key";
        }
        else
        {
            settings.BaseAddress = "https://example.test";
            settings.ApiKey = "session-key";
        }
        settings.SaveNow();
        var oldProfile = _store.Load().Translation;
        var oldKeys = TranslationCredentialStore.ReadSaved(oldProfile, credentials);
        Assert.AreEqual("session-key", racing ? oldKeys.RacingApiKey : oldKeys.ApiKey);

        if (racing)
        {
            settings.RacingBaseAddress += "/v1";
            Assert.AreEqual("session-key", settings.RacingApiKey);
            Assert.IsTrue(settings.CanBindRacingApiKey);
            Assert.IsNull(settings.BuildTranslationCredentials().RacingApiKey);
        }
        else
        {
            settings.BaseAddress += "/v1";
            Assert.AreEqual("session-key", settings.ApiKey);
            Assert.IsTrue(settings.CanBindApiKey);
            Assert.IsNull(settings.BuildTranslationCredentials().ApiKey);
        }
        settings.SaveNow();

        var currentProfile = _store.Load().Translation;
        var currentKeys = TranslationCredentialStore.ReadSaved(currentProfile, credentials);
        Assert.IsNull(racing ? currentKeys.RacingApiKey : currentKeys.ApiKey);
        oldKeys = TranslationCredentialStore.ReadSaved(oldProfile, credentials);
        Assert.AreEqual("session-key", racing ? oldKeys.RacingApiKey : oldKeys.ApiKey);

        settings.BindDraftKey(racing);
        settings.SaveNow();
        currentKeys = TranslationCredentialStore.ReadSaved(currentProfile, credentials);
        Assert.AreEqual("session-key", racing ? currentKeys.RacingApiKey : currentKeys.ApiKey);
        oldKeys = TranslationCredentialStore.ReadSaved(oldProfile, credentials);
        Assert.IsNull(racing ? oldKeys.RacingApiKey : oldKeys.ApiKey);
    }

    [STATestMethod]
    public void InactiveAiOptionsDoNotBlockFreeTranslationSettings()
    {
        var credentials = new FakeCredentialStore();
        using var settings = new SettingsViewModel(_store, credentials, _ => { });
        settings.TranslationProviderIndex = 1;
        settings.EnableRacing = true;
        settings.RacingBaseAddress = "invalid";
        settings.TranslationProviderIndex = 0;
        settings.RecordingShowCursor = false;

        settings.SaveNow();

        Assert.IsFalse(settings.HasError, settings.StatusText);
        Assert.IsFalse(_store.Load().Recording.ShowCursor);
        Assert.AreEqual(TranslationProviderKind.Edge, _store.Load().Translation.Provider);
    }

    [STATestMethod]
    public void DisabledAiRaceDoesNotValidateItsStoredAddress()
    {
        var credentials = new FakeCredentialStore();
        using var settings = new SettingsViewModel(_store, credentials, _ => { });
        settings.TranslationProviderIndex = 1;
        settings.EnableRacing = true;
        settings.RacingBaseAddress = "invalid";
        settings.EnableRacing = false;
        settings.SaveNow();
        Assert.IsFalse(settings.HasError, settings.StatusText);
        Assert.IsFalse(_store.Load().Translation.EnableRacing);
    }

    [STATestMethod]
    public void FailedAddressSaveRetainsThePreviousUsablePairUntilRetry()
    {
        var profile = SaveAiProfile();
        var credentials = new FakeCredentialStore();
        credentials.Write(profile.CredentialName, "old-key");
        using var settings = new SettingsViewModel(_store, credentials, _ => { });
        settings.BaseAddress = "https://new-main.example.test/v1";
        settings.ApiKey = "new-key";
        var blockedTempPath = Directory.CreateDirectory(_store.Path + ".tmp");
        try
        {
            settings.SaveNow();

            Assert.IsTrue(settings.HasError);
            var saved = _store.Load().Translation;
            Assert.AreEqual(profile.BaseAddress, saved.BaseAddress);
            Assert.AreEqual("old-key", TranslationCredentialStore.ReadSaved(saved, credentials).ApiKey);
            Assert.IsNull(TranslationCredentialStore.ReadSaved(saved with { BaseAddress = settings.BaseAddress }, credentials).ApiKey);
        }
        finally
        {
            blockedTempPath.Delete();
        }

        settings.SaveNow();

        Assert.IsFalse(settings.HasError, settings.StatusText);
        Assert.AreEqual(settings.BaseAddress, _store.Load().Translation.BaseAddress);
        Assert.AreEqual("new-key", TranslationCredentialStore.ReadSaved(_store.Load().Translation, credentials).ApiKey);
        Assert.IsNull(TranslationCredentialStore.ReadSaved(profile, credentials).ApiKey);
    }

    [STATestMethod]
    public void PasswordSaveFailureNeverReusesThePreviousKeyForTheNewAddress()
    {
        var profile = SaveAiProfile();
        var credentials = new FakeCredentialStore();
        credentials.Write(profile.CredentialName, "old-key");
        using var settings = new SettingsViewModel(_store, credentials, _ => { });
        settings.BaseAddress = "https://new-main.example.test/v1";
        settings.ApiKey = "new-key";
        credentials.FailOnceFor = profile.CredentialName;

        settings.SaveNow();

        Assert.IsTrue(settings.HasError);
        Assert.AreEqual(settings.BaseAddress, _store.Load().Translation.BaseAddress);
        Assert.IsNull(TranslationCredentialStore.ReadSaved(_store.Load().Translation, credentials).ApiKey);
        Assert.AreEqual("old-key", TranslationCredentialStore.ReadSaved(profile, credentials).ApiKey);

        settings.SaveNow();

        Assert.IsFalse(settings.HasError, settings.StatusText);
        Assert.AreEqual("new-key", TranslationCredentialStore.ReadSaved(_store.Load().Translation, credentials).ApiKey);
    }

    [STATestMethod]
    public void ExistingCloudOcrKeysRemainEditableWithoutChangingTranslation()
    {
        const string legacyIdSlot = "Screen.Translation.Tencent.SecretId";
        const string legacyKeySlot = "Screen.Translation.Tencent.SecretKey";
        var credentials = new FakeCredentialStore();
        credentials.Write(legacyIdSlot, "existing-id");
        credentials.Write(legacyKeySlot, "existing-key");
        using var settings = new SettingsViewModel(_store, credentials, _ => { });

        Assert.AreEqual("existing-id", settings.TencentSecretId);
        Assert.AreEqual("existing-key", settings.TencentSecretKey);
        settings.TencentSecretKey = "updated-key";
        settings.SaveNow();

        Assert.AreEqual("updated-key", credentials.Read(legacyKeySlot));
        Assert.AreEqual(TranslationProviderKind.Edge, settings.BuildTranslationProfile().Provider);
        Assert.IsNull(settings.BuildTranslationCredentials().ApiKey);
    }

    [STATestMethod]
    public void ConfiguredCredentialNamesCannotSelectOrDeleteAnotherCredential()
    {
        var profile = SaveAiProfile() with
        {
            CredentialName = "AnotherApp",
            RacingCredentialName = OcrProfile.TencentSecretKeyCredentialName
        };
        _store.Update(latest => latest.Translation = profile);
        var credentials = new FakeCredentialStore();
        credentials.Write("AnotherApp", "unrelated-key");
        credentials.Write(OcrProfile.TencentSecretKeyCredentialName, "tencent-key");
        credentials.Write(TranslationProfile.ApiKeyCredentialName, "legacy-key");
        using var settings = new SettingsViewModel(_store, credentials, _ => { });

        Assert.IsNull(settings.BuildTranslationCredentials().ApiKey);
        Assert.IsNull(settings.BuildTranslationCredentials().RacingApiKey);
        settings.ApiKey = "fresh-key";
        settings.SaveNow();
        settings.ApiKey = string.Empty;
        settings.SaveNow();

        Assert.IsNull(credentials.Read(TranslationProfile.ApiKeyCredentialName));
        Assert.AreEqual("unrelated-key", credentials.Read("AnotherApp"));
        Assert.AreEqual("tencent-key", credentials.Read(OcrProfile.TencentSecretKeyCredentialName));
        Assert.IsNull(TranslationCredentialStore.ReadSaved(profile, credentials).ApiKey);
        Assert.IsNull(TranslationCredentialStore.ReadSaved(profile, credentials).RacingApiKey);
    }

    [TestMethod]
    public void WindowsCredentialStoreRejectsNamesOutsideTheScreenSlots()
    {
        var credentials = new CredentialService();
        const string unrelatedName = "Screen.Unrelated-Settings-Test";
        Assert.ThrowsExactly<ArgumentException>(() => credentials.ReadCredential(unrelatedName));
        Assert.ThrowsExactly<ArgumentException>(() => credentials.Write(unrelatedName, "example"));
        Assert.ThrowsExactly<ArgumentException>(() => credentials.Delete(unrelatedName));
    }

    private TranslationProfile SaveAiProfile()
    {
        var settings = new AppSettings();
        settings.Translation = settings.Translation with
        {
            Provider = TranslationProviderKind.OpenAiCompatible,
            BaseAddress = "https://old-main.example.test/v1",
            RacingBaseAddress = "https://old-race.example.test/v1",
            EnableRacing = true,
            RacingModel = "racing-model"
        };
        _store.Save(settings);
        return settings.Translation;
    }

    private sealed class FakeCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, StoredCredential> _secrets = new();
        public string? FailOnceFor { get; set; }
        public List<string> Attempts { get; } = [];

        public string? Read(string targetName) => ReadCredential(targetName)?.Secret;

        public StoredCredential? ReadCredential(string targetName) => _secrets.GetValueOrDefault(targetName);

        public void Write(string targetName, string secret, string? endpointScope = null)
        {
            RecordAttempt(targetName);
            _secrets[targetName] = new StoredCredential(secret, endpointScope);
        }

        public void Delete(string targetName)
        {
            RecordAttempt(targetName);
            _secrets.Remove(targetName);
        }

        private void RecordAttempt(string targetName)
        {
            Attempts.Add(targetName);
            if (FailOnceFor == targetName)
            {
                FailOnceFor = null;
                throw new IOException("Credential store unavailable.");
            }
        }
    }
}
