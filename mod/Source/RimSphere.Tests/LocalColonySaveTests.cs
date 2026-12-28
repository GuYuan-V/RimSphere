using RimSphere.Client.UI;
using Xunit;

namespace RimSphere.Tests;

public sealed class LocalColonySaveTests
{
    [Fact]
    public void MenuFiltersByGameServerAccountAndDateAndKeepsLegacySaves()
    {
        var folder = Directory.CreateTempSubdirectory("RimSpherePicker-");
        var files = new List<string>();
        try
        {
            void Write(string file, string address, string owner, int age)
            {
                string path = Path.Combine(folder.FullName, file + ".rws");
                string player = owner.Length == 0 ? "" : $"<rimsphere_owner>{owner}</rimsphere_owner>";
                File.WriteAllText(path, $"""
                    <savegame><game><components>
                      <li Class="RimSphere.Client.RimSphereGameComponent">
                        <rimsphere_colonyName>星河</rimsphere_colonyName>
                        <rimsphere_serverAddress>{address}</rimsphere_serverAddress>{player}
                      </li>
                    </components></game></savegame>
                    """);
                files.Add(path);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-age));
            }
            Write("old", "Realm.example:25670", "", 4);
            Write("my-save", "realm.example", "owner", 1);
            Write("other-user", "realm.example", "other", 0);
            Write("other-port", "realm.example:25671", "owner", 0);
            Write("RimSphere-Offline-temp", "realm.example", "owner", 0);
            Write("RimSphere-Online-temp", "realm.example", "owner", 0);
            Write("other-host", "different.example", "owner", 0);
            Write("secure", "wss://realm.example", "owner", 0);
            Write("bad", "&", "owner", 0);
            var matches = LocalColonySave.FindMatches(folder.FullName, "realm.example:25670", "owner", default);
            Assert.Equal(["my-save", "old"], matches.Select(s => s.Name));
            Assert.All(matches, s => Assert.Equal("星河", s.Colony));
            var secure = LocalColonySave.FindMatches(folder.FullName, "wss://realm.example:443", "owner", default);
            Assert.Equal("secure", Assert.Single(secure).Name);
            Assert.Throws<OperationCanceledException>(() =>
                LocalColonySave.FindMatches(folder.FullName, "realm.example", "owner", new CancellationToken(true)));
        }
        finally
        {
            foreach (string file in files) File.Delete(file);
            folder.Delete();
        }
    }
}
