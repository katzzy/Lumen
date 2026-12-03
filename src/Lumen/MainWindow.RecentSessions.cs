using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Lumen.Core;

namespace Lumen;

public partial class MainWindow
{
    private const int RecentSessionLimit = 12;
    private Guid[] recentSessions = [];

    private sealed record SavedSessionRow(SessionProfile Profile, string Description, Geometry Icon)
    {
        public string AccessibleName => $"Open {Profile.Name}, {Description}";
    }

    private void UpdateStartProfiles()
    {
        var profilesById = saved.ToDictionary(profile => profile.Id);
        var recent = recentSessions.Where(profilesById.ContainsKey).Select(id => profilesById[id]).Take(3).ToArray();
        var profiles = recent.Length == 0 ? saved.Take(3) : recent;
        RecentHeading.Text = recent.Length == 0 ? "Saved sessions" : "Recent saved sessions";
        RecentList.ItemsSource = profiles.Select(profile =>
        {
            string description = profile.Ssh is { } ssh ? $"{ssh.Display} · SSH"
                : profile.Port.Length == 0 ? "Serial · COM port not set" : $"{profile.Port} · {profile.Settings.Baud} baud";
            string icon = profile.Ssh is null ? "SerialSessionIcon" : "SshSessionIcon";
            return new SavedSessionRow(profile, description, (Geometry)FindResource(icon));
        }).ToArray();
        RecentSessions.Visibility = saved.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void RecentSessionClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SessionProfile profile }) await Run(() => OpenSavedProfile(profile));
    }

    private string RecentSessionPath() => Path.ChangeExtension(ProfilePath(), ".recent.json");

    private async Task RememberSavedSession(Guid id)
    {
        if (id == Guid.Empty) return;
        await profileGate.WaitAsync();
        try
        {
            recentSessions = MoveToFront(id, recentSessions);
            UpdateStartProfiles();
            string path = RecentSessionPath();
            recentSessions = await Task.Run(async () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using var lease = await FileLease.AcquireAsync(path, "Recent sessions are busy.");
                var order = MoveToFront(id, (await ReadRecentSessions(path)).Concat(recentSessions));
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(order));
                    File.Move(temporary, path, overwrite: true);
                }
                finally { File.Delete(temporary); }
                return order;
            });
            UpdateStartProfiles();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Opening a session must still work if its usage history cannot be saved.
        }
        finally { profileGate.Release(); }
    }

    private static Guid[] MoveToFront(Guid id, IEnumerable<Guid> order) =>
        order.Prepend(id).Where(value => value != Guid.Empty).Distinct().Take(RecentSessionLimit).ToArray();

    private static async Task<Guid[]> ReadRecentSessions(string path)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var order = await JsonSerializer.DeserializeAsync<Guid[]>(stream) ?? [];
            return order.Where(id => id != Guid.Empty).Distinct().Take(RecentSessionLimit).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }
}
