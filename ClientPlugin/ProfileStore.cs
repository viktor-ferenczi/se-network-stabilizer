using System;
using System.IO;
using System.Text;
using System.Xml.Serialization;
using Shared.Stabilizer;
using VRage.FileSystem;
using VRage.Utils;

namespace ClientPlugin;

// Network profiles of the servers played on, one file per server under
// Storage/NetworkStabilizer/Profiles, so the next connection starts from the
// link quality measured last time instead of from a perfect network.
public static class ProfileStore
{
    private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(NetworkProfile));

    private static string Folder =>
        Path.Combine(MyFileSystem.UserDataPath, "Storage", "NetworkStabilizer", "Profiles");

    private static string PathOf(string server)
    {
        var name = new StringBuilder(server.Length);
        foreach (var c in server)
            name.Append(char.IsLetterOrDigit(c) || c == '.' || c == '-' ? c : '_');
        return Path.Combine(Folder, name + ".xml");
    }

    public static NetworkProfile Load(string server)
    {
        var path = PathOf(server);
        if (!File.Exists(path))
            return null;

        try
        {
            using (var reader = File.OpenText(path))
                return (NetworkProfile)Serializer.Deserialize(reader);
        }
        catch (Exception e)
        {
            MyLog.Default.Warning(
                $"{Plugin.Name}: Failed to read network profile {path}: {e.Message}"
            );
            return null;
        }
    }

    public static void Save(string server, NetworkProfile profile)
    {
        var path = PathOf(server);
        try
        {
            Directory.CreateDirectory(Folder);
            var temp = path + ".tmp";
            using (var writer = File.CreateText(temp))
                Serializer.Serialize(writer, profile);
            if (File.Exists(path))
                File.Delete(path);
            File.Move(temp, path);
        }
        catch (Exception e)
        {
            MyLog.Default.Warning(
                $"{Plugin.Name}: Failed to write network profile {path}: {e.Message}"
            );
        }
    }
}
