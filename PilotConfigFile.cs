using System.Text.Json;
using System.Text.Json.Nodes;

namespace G14Pilot;

/// <summary>Edits the "games" map in pilot.json (process name -> label) without disturbing the rest of the file.</summary>
public static class PilotConfigFile
{
    public static void AddGame(string dataDir, string process, string label)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            string path = Path.Combine(dataDir, "pilot.json");
            JsonNode root = File.Exists(path) ? (JsonNode.Parse(File.ReadAllText(path)) ?? new JsonObject()) : new JsonObject();
            if (root is not JsonObject obj) obj = new JsonObject();
            if (obj["games"] is not JsonObject games) { games = new JsonObject(); obj["games"] = games; }
            games[process] = label;
            File.WriteAllText(path, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* the game still works for this run */ }
    }
}
