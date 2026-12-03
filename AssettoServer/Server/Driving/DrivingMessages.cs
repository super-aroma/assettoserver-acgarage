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
        ? $"ドライバーポイント {r.Points} pt・{License(color)}免許・所持金 {N(r.Money)} Cr"
        : $"Driver points {r.Points} pt, {License(color)} licence, {N(r.Money)} Cr";

    public string Contact(int points, int total) => _ja
        ? $"接触 −{points} pt（{total} pt）"
        : $"Contact -{points} pt ({total} pt)";

    public string Streak(float km, int points, long money, int total) => _ja
        ? $"無事故 {Kph(km)} km ボーナス +{points} pt・+{N(money)} Cr（{total} pt）"
        : $"{Kph(km)} km without a contact: +{points} pt, +{N(money)} Cr ({total} pt)";

    public string LicenseChanged(LicenseColor color) => _ja
        ? $"免許が{License(color)}になりました"
        : $"Your licence is now {License(color)}";

    public string LapBest(uint ms, string car, int rank) => _ja
        ? $"自己ベスト {DrivingRules.FormatLap(ms)}（{car}、{rank} 位）"
        : $"Personal best {DrivingRules.FormatLap(ms)} ({car}, #{rank})";

    /// <param name="kph">The measured speed</param>
    /// <param name="capKph">The speed limit of the police (SpeedCapKph)</param>
    public string StopRequest(float kph, float capKph) => _ja
        ? $"【警察】速度超過です（測定 {Kph(kph)} km/h、上限 {Kph(capKph)} km/h）。{Side}に寄せて止まってください。"
        : $"[Police] Speeding: measured {Kph(kph)} km/h (limit {Kph(capKph)} km/h). Pull over to the {Side} and stop.";

    public string StopCancelled() => _ja
        ? "【警察】パトカーが向かえないため、停止の指示を取り消します。反則はありません。"
        : "[Police] The police car can't reach you: the stop is cancelled. No ticket.";

    public string MoveOver() => _ja
        ? $"【警察】一番{Side}の車線か路肩に寄せて止まってください。"
        : $"[Police] Stop in the {Side}most lane or on the shoulder.";

    public string StopConfirmed() => _ja
        ? "【警察】そのまま停車していてください。"
        : "[Police] Stay where you are.";

    public string Ticket(float kph, float capKph, int points, long fine, int total) => _ja
        ? $"【警察】速度超過（測定 {Kph(kph)} km/h、上限 {Kph(capKph)} km/h）：−{points} pt、反則金 {N(fine)} Cr。安全運転でお願いします。（{total} pt）"
        : $"[Police] Speeding (measured {Kph(kph)} km/h, limit {Kph(capKph)} km/h): -{points} pt, fine {N(fine)} Cr. Drive safely. ({total} pt)";

    /// <param name="inApp">An official server: classes are bought in the AC Garage app</param>
    public string TierLocked(string tier, long price, long money, bool inApp = false) => _ja
        ? $"{tier} クラスは未購入です（{N(price)} Cr、所持金 {N(money)} Cr）。" + (inApp ? BuyInApp() : $"下のクラスの車で入り、チャットで /buy {tier} と打つと買えます")
        : $"Class {tier} not bought yet ({N(price)} Cr, you have {N(money)} Cr). " + (inApp ? BuyInApp() : $"Join with a lower class and type /buy {tier} in the chat");

    public string PoliceLocked(LicenseColor color, int points) => _ja
        ? $"パトカーはゴールド免許の人だけが運転できます（あなた: {License(color)}免許、{points} pt）"
        : $"Police cars are for gold licences only (yours: {License(color)}, {points} pt)";

    public string Bought(string tier, long price, long money) => _ja
        ? $"{tier} クラスを購入しました（−{N(price)} Cr、残り {N(money)} Cr）"
        : $"Class {tier} bought (-{N(price)} Cr, {N(money)} Cr left)";

    /// <summary>/buy on an official server: the central wallet buys classes in the app only</summary>
    public string BuyInApp() => _ja ? "クラスは AC Garage アプリで購入してください" : "Buy classes in the AC Garage app";

    public string AlreadyOwned(string tier) => _ja ? $"{tier} クラスはもう乗れます" : $"You can already drive class {tier}";

    public string NotEnoughMoney(string tier, long price, long money) => _ja
        ? $"所持金が足りません（{tier} クラス {N(price)} Cr、所持金 {N(money)} Cr）"
        : $"Not enough money (class {tier} {N(price)} Cr, you have {N(money)} Cr)";

    public string TierList(string list) => _ja ? $"クラス: {list}" : $"Classes: {list}";
    public string TierItem(string tier, long price, bool open) => _ja
        ? $"{tier} {(price <= 0 ? "無料" : N(price) + " Cr")}{(open ? " ✓" : "")}"
        : $"{tier} {(price <= 0 ? "free" : N(price) + " Cr")}{(open ? " ✓" : "")}";
    public string UnknownTier(string list) => _ja ? $"そのクラスはありません（{list}）" : $"No such class ({list})";

    public string Stats(DriverRecord r, LicenseColor color) => _ja
        ? $"{r.Points} pt・{License(color)}免許・所持金 {N(r.Money)} Cr・{r.Km.ToString("0", CultureInfo.InvariantCulture)} km・取り締まり {r.Tickets} 回・逃走 {r.Escapes} 回"
        : $"{r.Points} pt, {License(color)} licence, {N(r.Money)} Cr, {r.Km.ToString("0", CultureInfo.InvariantCulture)} km, {r.Tickets} tickets, {r.Escapes} escapes";

    public string Flagged(string name, float kph) => _ja
        ? $"【無線】{name} が {Kph(kph)} km/h。パッシングかクラクション、/stop で停止を求められます"
        : $"[Radio] {name} at {Kph(kph)} km/h. Flash, honk or /stop to ask for a stop";

    public string PoliceWelcome() => _ja
        ? "パトカーです。近くの速度超過の車を無線で知らせます。パッシングかクラクション、/stop で停止を求めてください。接触すると権限が止まります"
        : "Police car: the radio tells you about speeding cars nearby. Flash, honk or /stop to ask them to stop. Touching a car suspends your powers";

    public string PoliceRequested(string name) => _ja ? $"{name} に停止を求めました" : $"You asked {name} to stop";
    public string PoliceTargetStopped(string name) => _ja ? $"{name} が停車しました。後ろに停めてください" : $"{name} stopped. Stop behind it";
    public string PoliceTicketDone(string name, int points, long money) => _ja
        ? $"{name} を取り締まりました（+{points} pt、+{N(money)} Cr）"
        : $"Ticket for {name} (+{points} pt, +{N(money)} Cr)";
    public string PoliceEscaped(string name) => _ja ? $"{name} が逃走しました" : $"{name} escaped";
    public string PoliceNoTarget() => _ja ? "近くに停止を求められる車がありません" : "No car to stop nearby";
    public string NotPolice() => _ja ? "/stop はパトカーの枠でだけ使えます" : "/stop works in police cars only";
    /// <summary>The driving commands on a server with Driving.Enabled that is not official (DrivingParams.IsActive)</summary>
    public string OfficialOnly() => _ja ? "ドライバーポイント・クラス・警察は公式サーバーだけの機能です" : "Driver points, classes and the police are on official ACGarage servers only";
    public string RamPolice(int points, int total) => _ja
        ? $"【警察】パトカーへの接触 −{points} pt（{total} pt）"
        : $"[Police] Hitting a police car -{points} pt ({total} pt)";

    public string PoliceSuspended(int points, float minutes) => _ja
        ? $"【警察】接触したため −{points} pt、{Kph(minutes)} 分間パトカーの権限を止めます（止まっているあいだにまた当てると倍の時間）"
        : $"[Police] Contact: -{points} pt, no police powers for {Kph(minutes)} min (twice as long for another one meanwhile)";

    public string Courtesy(int points, int total) => _ja
        ? $"サンキューハザード +{points} pt（{total} pt）"
        : $"Thank-you hazards +{points} pt ({total} pt)";

    /// <param name="name">The player who thanked, null for an AI car</param>
    public string CourtesyThanked(string? name, int points, long money, int total) => _ja
        ? $"{(name == null ? "AI 車両" : name + " さん")}からお礼 +{points} pt{(money > 0 ? $"・+{N(money)} Cr" : "")}（{total} pt）"
        : $"Thanks from {name ?? "an AI car"} +{points} pt{(money > 0 ? $", +{N(money)} Cr" : "")} ({total} pt)";

    /// <param name="right">The right lane is closed (else the left)</param>
    public string ClosureAhead(bool right, ClosureKind kind, float meters) => _ja
        ? $"この先 車線規制（{(right ? "右" : "左")}車線）：{(kind == ClosureKind.Roadworks ? "工事" : "故障車")}、{Kph(meters)} m 先"
        : $"Lane closed ahead ({(right ? "right" : "left")} lane): {(kind == ClosureKind.Roadworks ? "roadworks" : "broken-down car")} in {Kph(meters)} m";

    public string ClosurePassed(int points, int total) => _ja
        ? $"車線規制を安全に通過 +{points} pt（{total} pt）"
        : $"Passed the lane closure safely +{points} pt ({total} pt)";

    public string Escaped(int points, long fine, int total) => _ja
        ? $"【警察】停止の指示に従わなかったため、−{points} pt、反則金 {N(fine)} Crです。（{total} pt）"
        : $"[Police] You did not stop: -{points} pt, fine {N(fine)} Cr. ({total} pt)";
}
