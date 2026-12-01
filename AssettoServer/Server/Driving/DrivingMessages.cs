using System.Globalization;

namespace AssettoServer.Server.Driving;

/// <summary>Chat messages of the driver points and the police (Driving.Language: ja or en)</summary>
public sealed class DrivingMessages
{
    private readonly bool _ja;
    private readonly bool _slowSideLeft;

    /// <param name="slowSideLeft">The slow lane is on the left (Japan), the side to pull over to</param>
    public DrivingMessages(string language, bool slowSideLeft = true)
    {
        _ja = language != "en";
        _slowSideLeft = slowSideLeft;
    }

    private string Side => _ja ? (_slowSideLeft ? "左" : "右") : (_slowSideLeft ? "left" : "right");

    private static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
    private static string Kph(float value) => value.ToString("0", CultureInfo.InvariantCulture);

    public string License(LicenseColor color) => _ja
        ? color switch { LicenseColor.Green => "グリーン", LicenseColor.Gold => "ゴールド", _ => "ブルー" }
        : color switch { LicenseColor.Green => "green", LicenseColor.Gold => "gold", _ => "blue" };

    public string Welcome(DriverRecord r, LicenseColor color) => _ja
        ? $"ドライバーポイント {r.Points} pt・{License(color)}免許・所持金 {N(r.Money)} 円"
        : $"Driver points {r.Points} pt, {License(color)} licence, {N(r.Money)} yen";

    public string Contact(int points, int total) => _ja
        ? $"接触 −{points} pt（{total} pt）"
        : $"Contact -{points} pt ({total} pt)";

    public string Streak(float km, int points, long money, int total) => _ja
        ? $"無事故 {Kph(km)} km ボーナス +{points} pt・+{N(money)} 円（{total} pt）"
        : $"{Kph(km)} km without a contact: +{points} pt, +{N(money)} yen ({total} pt)";

    public string LicenseChanged(LicenseColor color) => _ja
        ? $"免許が{License(color)}になりました"
        : $"Your licence is now {License(color)}";

    public string LapBest(uint ms, string car, int rank) => _ja
        ? $"自己ベスト {DrivingRules.FormatLap(ms)}（{car}、{rank} 位）"
        : $"Personal best {DrivingRules.FormatLap(ms)} ({car}, #{rank})";

    public string StopRequest(float kph) => _ja
        ? $"【警察】速度超過（{Kph(kph)} km/h）です。{Side}に寄せて止まってください。"
        : $"[Police] Speeding ({Kph(kph)} km/h). Pull over to the {Side} and stop.";

    public string MoveOver() => _ja
        ? $"【警察】一番{Side}の車線か路肩に寄せて止まってください。"
        : $"[Police] Stop in the {Side}most lane or on the shoulder.";

    public string StopConfirmed() => _ja
        ? "【警察】そのまま停車していてください。"
        : "[Police] Stay where you are.";

    public string Ticket(float kph, int points, long fine, int total) => _ja
        ? $"【警察】速度超過 {Kph(kph)} km/h：−{points} pt、反則金 {N(fine)} 円。安全運転でお願いします。（{total} pt）"
        : $"[Police] Speeding {Kph(kph)} km/h: -{points} pt, fine {N(fine)} yen. Drive safely. ({total} pt)";

    public string Escaped(int points, long fine, int total) => _ja
        ? $"【警察】停止の指示に従わなかったため、−{points} pt、反則金 {N(fine)} 円です。（{total} pt）"
        : $"[Police] You did not stop: -{points} pt, fine {N(fine)} yen. ({total} pt)";
}
