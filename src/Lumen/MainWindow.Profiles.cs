using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Lumen.Core;
using Microsoft.Win32;

namespace Lumen;

public partial class MainWindow
{
    private readonly SemaphoreSlim profileGate = new(1, 1);
    private SessionProfile[] saved = [];
    private string? storePath;
    private bool savedLoadFailed;
    private bool newSessionOpen;

    private async Task NewSession()
    {
        if (newSessionOpen) return;
        newSessionOpen = true;
        try
        {
            if (devices.Length == 0) await RefreshPorts();
            if (closing) return;
            var dialog = new SessionDialog(this, devices);
            if (dialog.ShowDialog() != true || dialog.Profile is not { } profile) return;
            bool save = dialog.Save;
            SessionProfile? replacement = null;
            if (save && saved.FirstOrDefault(existing => SameName(existing.Name, profile.Name)) is { } named)
            {
                var reply = FormDialog.Confirm(this, "Replace saved session",
                    $"A saved session named “{profile.Name}” already exists.", "Replace", "Open only");
                if (reply == Confirmation.Cancel) return;
                save = reply == Confirmation.Accept;
                if (save) replacement = named;
            }
            await OpenProfile(profile, save, replacement);
        }
        finally { newSessionOpen = false; }
    }

    private async Task OpenProfile(SessionProfile profile, bool save = false, SessionProfile? replacement = null)
    {
        TabItem? starter = Tabs.SelectedItem is TabItem
        {
            Tag: Workspace { IsStart: true,
                Session: { State: SessionState.Offline, Received: 0 }, Input: { Mode: PromptMode.None, Text: "" } }
        } item ? item : null;
        Workspace tab = AddTab(profile);
        if (starter is not null) Tabs.Items.Remove(starter);
        Console.Focus();
        try
        {
            if (save) await SaveProfile(tab, replacement);
            if (!closing && Tabs.Items.OfType<TabItem>().Any(existing => ReferenceEquals(existing.Tag, tab)))
            {
                await Connect(tab);
                if (save) await RememberSavedSession(tab.SavedProfileId);
            }
        }
        catch (Exception ex) { tab.Report(tab.Stamp, ex.Message); }
        Refresh(force: true);
    }

    private async Task OpenSavedProfile(SessionProfile profile)
    {
        var item = Tabs.Items.OfType<TabItem>().FirstOrDefault(open =>
            open.Tag is Workspace tab && profile.Id != Guid.Empty && tab.SavedProfileId == profile.Id);
        if (item?.Tag is not Workspace existing)
        {
            await OpenProfile(profile);
        }
        else
        {
            Tabs.SelectedItem = item;
            Console.Focus();
            if (existing.Session.State == SessionState.Offline && existing.Input.Mode == PromptMode.None)
                await Connect(existing);
        }
        await RememberSavedSession(profile.Id);
    }

    private string ProfilePath() => storePath ??= File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.flag"))
        ? Path.Combine(AppContext.BaseDirectory, "data", "sessions.json")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumen2", "sessions.json");

    private async Task LoadSaved()
    {
        await profileGate.WaitAsync();
        try
        {
            string path = ProfilePath();
            string recentPath = RecentSessionPath();
            saved = await Task.Run(() => ProfileStore.LoadSavedAsync(path));
            recentSessions = await Task.Run(() => ReadRecentSessions(recentPath));
            UpdateStartProfiles();
            savedLoadFailed = false;
        }
        catch (ProfileReadException)
        {
            savedLoadFailed = true;
            throw;
        }
        finally { profileGate.Release(); }
    }

    private sealed class ProfileNameConflict(SessionProfile existing) : Exception
    {
        public SessionProfile Existing { get; } = existing;
    }

    private async Task SaveProfile(Workspace tab, SessionProfile? replacement = null,
        Func<SessionProfile, bool>? confirmReplace = null)
    {
        if (tab.Demo) throw new InvalidOperationException("Memory demo sessions are temporary.");
        var profile = tab.Profile;
        var id = tab.SavedProfileId;
        string? confirmed = replacement is null ? null : JsonSerializer.Serialize(replacement);
        SessionProfile[] next;
        while (true)
        {
            try
            {
                next = await UpdateSaved(tab, items =>
                {
                    var original = items.FirstOrDefault(item => item.Id == id);
                    var named = items.FirstOrDefault(item => SameName(item.Name, profile.Name));
                    if (named is not null && original is not null && named.Id != original.Id)
                        throw new IOException("Another saved session already has this name.");
                    if (named is not null && original is null &&
                        (confirmed is null || JsonSerializer.Serialize(named) != confirmed))
                        throw new ProfileNameConflict(named);
                    var updated = profile with { Id = (original ?? named)?.Id ?? Guid.NewGuid() };
                    return items.Where(item => item.Id != updated.Id).Append(updated).ToArray();
                }, "Session saved.");
                break;
            }
            catch (ProfileNameConflict conflict)
            {
                var existing = conflict.Existing;
                bool accepted = confirmReplace?.Invoke(existing) ?? (FormDialog.Confirm(this, "Replace saved session",
                    $"Replace the saved session “{existing.Name}”?", "Replace") == Confirmation.Accept);
                if (!accepted) return;
                confirmed = JsonSerializer.Serialize(existing);
            }
        }
        Guid savedId = next.Single(item => SameName(item.Name, profile.Name)).Id;
        foreach (var item in Tabs.Items.OfType<TabItem>())
            if (item.Tag is Workspace other && other != tab && other.SavedProfileId == savedId)
                other.SavedProfileId = Guid.Empty;
        tab.SavedProfileId = savedId;
    }

    private async Task ImportProfiles(Workspace tab)
    {
        var picker = new OpenFileDialog { Filter = "JSON profiles|*.json" };
        if (picker.ShowDialog(this) != true) return;
        var imported = await Task.Run(() => ProfileStore.LoadAsync(picker.FileName));
        await UpdateSaved(tab, items =>
        {
            var merged = items.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var profile in imported)
            {
                Guid id = merged.TryGetValue(profile.Name, out var previous) ? previous.Id : Guid.NewGuid();
                merged[profile.Name] = profile with { Id = id };
            }
            return merged.Values.ToArray();
        }, $"Imported {imported.Length} profiles.");
    }

    private async Task ExportProfiles(Workspace tab)
    {
        var picker = new SaveFileDialog { Filter = "JSON profiles|*.json", FileName = "lumen-sessions.json" };
        if (picker.ShowDialog(this) != true) return;
        string path = ProfilePath();
        if (SameName(Path.GetFullPath(path), Path.GetFullPath(picker.FileName)))
            throw new IOException("Select a different file for the export.");
        if (savedLoadFailed) throw SavedRecoveryRequired();
        SessionProfile[] snapshot;
        try { snapshot = await Task.Run(() => ProfileStore.LoadSavedAsync(path)); }
        catch (ProfileReadException) { savedLoadFailed = true; throw; }
        try { await Task.Run(() => ProfileStore.SaveAsync(picker.FileName, snapshot)); }
        catch (Exception ex) { throw new IOException("Export failed. " + ex.Message, ex); }
        tab.Report(tab.Stamp, $"Exported {snapshot.Length} profiles.");
    }

    private async Task DeleteProfile(Workspace tab)
    {
        if (saved.Length == 0) throw new InvalidOperationException("There are no saved profiles.");
        var form = new FormDialog(this, "Delete saved profile", 410);
        var choice = form.Choice("_Profile", saved.Select(x => x.Name), saved[0].Name);
        if (form.ShowDialog() != true) return;
        var name = (string)choice.SelectedItem;
        var profile = saved.FirstOrDefault(item => SameName(item.Name, name));
        if (profile is not null)
            await UpdateSaved(tab, items => items.Where(x => x.Id != profile.Id).ToArray(), "Saved profile deleted.");
    }

    private async Task<SessionProfile[]> UpdateSaved(Workspace tab, Func<SessionProfile[], SessionProfile[]> edit, string result)
    {
        await profileGate.WaitAsync();
        try
        {
            if (savedLoadFailed) throw SavedRecoveryRequired();
            string path = ProfilePath();
            saved = await Task.Run(() => ProfileStore.UpdateAsync(path, edit));
            UpdateStartProfiles();
            tab.Report(tab.Stamp, result);
            return saved;
        }
        catch (ProfileReadException ex)
        {
            savedLoadFailed = true;
            throw new IOException("Session save blocked. " + ex.Message + " Repair the file and reload saved sessions.", ex);
        }
        catch (ProfileNameConflict) { throw; }
        catch (Exception ex) { throw new IOException("Session save failed. " + ex.Message, ex); }
        finally { profileGate.Release(); }
    }

    private static IOException SavedRecoveryRequired() =>
        new("Repair the saved profiles file and select Reload saved sessions before saving.");

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
