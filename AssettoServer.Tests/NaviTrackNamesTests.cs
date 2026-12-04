using AssettoServer.Server.Navi;

namespace AssettoServer.Tests;

/// <summary>
/// The names files that ship next to the server (AssettoServer/navi/&lt;track&gt;.yml): they read, everything they refer
/// to is in them, and their positions lie on the track. Only the files themselves: no track data here (whether each
/// entry meets its road is checked against the track's graph, which stays out of the repository).
/// </summary>
public class NaviTrackNamesTests
{
    private const string Srp = "shutoko_revival_project_094_ptb1";

    // Shutoko Revival Project: about 23 km by 27 km, from 本牧 / みなとみらい (south-west) to the Aqua-Line (south-east)
    // and 竹橋 / 新宿 (north). The bounds of its teleport points with a few kilometres to spare
    private const float MinX = -12_000, MaxX = 13_000, MinZ = -11_500, MaxZ = 17_500, MinY = -40, MaxY = 80;

    private static readonly string[] Kinds = ["jct", "exit", "pa", "entrance", "toll", "fork"];

    private static NaviAnnotationFile Load(string track)
    {
        string path = Path.Join(AppContext.BaseDirectory, "navi", $"{track}.yml");
        Assert.That(File.Exists(path), Is.True, $"{path} ships next to the server");
        return NaviAnnotationFile.Parse(File.ReadAllText(path));
    }

    [Test]
    public void Srp_EverythingItRefersToIsInTheFile()
    {
        var file = Load(Srp);
        var routes = file.Routes.Select(r => r.Id).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(file.Track, Is.EqualTo(Srp));
            Assert.That(file.Frame.Scale, Is.EqualTo(1), "positions in metres of the track");
            Assert.That(file.Junctions, Is.Not.Empty);
            Assert.That(routes, Is.Unique);
            Assert.That(routes, Has.None.Empty);

            foreach (var (id, name) in file.Names)
            {
                Assert.That(name.Ja, Is.Not.Null.And.Not.Empty, $"name {id}: ja");
                Assert.That(name.En, Is.Not.Null.And.Not.Empty, $"name {id}: en");
                // What the voice says: kana only (and the long vowel mark)
                Assert.That(name.Kana, Does.Match(@"^[\p{IsHiragana}\p{IsKatakana}ー ]+$"), $"name {id}: kana");
            }

            foreach (var route in file.Routes)
            {
                Assert.That(route.Ja, Is.Not.Null.And.Not.Empty, $"route {route.Id}: ja");
                Assert.That(route.Clip, Does.StartWith("rt."), $"route {route.Id}: clip");
                Assert.That(route.Path, Has.Count.GreaterThanOrEqualTo(2), $"route {route.Id}: a path of at least two points");
                Assert.That(route.Line, Is.Not.Null.And.Not.Empty, $"route {route.Id}: line");
                if (route.Shield != null) Assert.That(route.Shield, Does.Match("^[A-Z]?[0-9]{0,2}$").And.Not.Empty, $"route {route.Id}: shield");
            }

            // Both directions of a road are one line with one number
            foreach (var line in file.Routes.GroupBy(r => r.Line))
                Assert.That(line.Select(r => r.Shield).Distinct().Count(), Is.EqualTo(1), $"line {line.Key}: one shield");

            for (int i = 0; i < file.Junctions.Count; i++)
            {
                var j = file.Junctions[i];
                string what = $"junction {i} ({j.Name ?? j.Kind})";
                Assert.That(Kinds, Does.Contain(j.Kind), $"{what}: kind");
                // A junction says which way goes where; an exit or a PA only names the place (the way off is the one
                // that isn't the main road)
                if (j.Kind == "jct") Assert.That(j.Branches, Is.Not.Empty, $"{what}: at least the branch it names");
                if (j.Name != null) Assert.That(file.Names.Keys, Does.Contain(j.Name), $"{what}: name");
                // The clip of the place's name goes with its kind: 「…ジャンクションを、」「…出口です。」「…パーキングエリアです。」
                string? prefix = j.Kind switch { "jct" => "jct.", "exit" => "ic.", "pa" => "pa.", _ => null };
                if (j.Clip != null) Assert.That(prefix != null && j.Clip.StartsWith(prefix), Is.True, $"{what}: clip {j.Clip} for a {j.Kind}");
                if (j.Clip != null) Assert.That(j.Name, Is.Not.Null, $"{what}: a clip with no name to show");

                foreach (var branch in j.Branches)
                {
                    if (branch.Route != null) Assert.That(routes, Does.Contain(branch.Route), $"{what}: route {branch.Route}");
                    Assert.That(branch.Signs, Has.Count.LessThanOrEqualTo(3), $"{what}: at most three names on a sign");
                    foreach (string sign in branch.Signs) Assert.That(file.Names.Keys, Does.Contain(sign), $"{what}: sign {sign}");
                }
            }

            foreach (var (group, landmark) in file.Landmarks)
            {
                Assert.That(landmark.Ja, Is.Not.Null.And.Not.Empty, $"landmark {group}: ja");
                Assert.That(landmark.Kana, Does.Match(@"^[\p{IsHiragana}\p{IsKatakana}ー ]+$"), $"landmark {group}: kana");
                if (landmark.Clip != null) Assert.That(landmark.Clip, Does.StartWith("lm."), $"landmark {group}: clip");
            }
        });
    }

    [Test]
    public void Srp_PositionsAreOnTheTrack()
    {
        var file = Load(Srp);
        var positions = new List<(string What, List<float> At)>();
        for (int i = 0; i < file.Junctions.Count; i++)
        {
            var j = file.Junctions[i];
            positions.Add(($"junction {i} ({j.Name ?? j.Kind})", j.At));
            for (int b = 0; b < j.Branches.Count; b++) positions.Add(($"junction {i} ({j.Name ?? j.Kind}) branch {b}", j.Branches[b].Toward));
        }

        foreach (var route in file.Routes)
        {
            for (int p = 0; p < route.Path.Count; p++) positions.Add(($"route {route.Id} point {p}", route.Path[p]));
        }

        for (int i = 0; i < file.Merges.Count; i++) positions.Add(($"merge {i}", file.Merges[i].At));
        for (int i = 0; i < file.Tolls.Count; i++) positions.Add(($"toll {i}", file.Tolls[i].At));

        Assert.Multiple(() =>
        {
            foreach (var (what, at) in positions)
            {
                Assert.That(at, Has.Count.InRange(2, 3), $"{what}: x, z and maybe the height");
                if (at.Count < 2) continue;
                Assert.That(at[0], Is.InRange(MinX, MaxX), $"{what}: x");
                Assert.That(at[1], Is.InRange(MinZ, MaxZ), $"{what}: z");
                if (at.Count == 3) Assert.That(at[2], Is.InRange(MinY, MaxY), $"{what}: height");
                // Hand-picked places, rounded to the metre
                Assert.That(at.All(v => v == MathF.Round(v)), Is.True, $"{what}: whole metres");
            }

            // Two entries for one place: the second would be left out
            var places = file.Junctions.Select(j => (X: j.At.ElementAtOrDefault(0), Z: j.At.ElementAtOrDefault(1))).ToList();
            Assert.That(places, Is.Unique, "one entry per junction");
        });
    }
}
