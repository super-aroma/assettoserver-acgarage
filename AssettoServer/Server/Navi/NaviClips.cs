using System;
using System.Collections.Generic;

namespace AssettoServer.Server.Navi;

/// <summary>
/// ACGarage (Navi): the voice clips of a manoeuvre. Clip ids are those of the voice pack list (phrases.csv of the
/// design: category.name, stable for good). The server only names the clips; the script decides when to speak and
/// puts the distance in front ("call" sentences).
/// </summary>
public static class NaviClips
{
    /// <summary>A distance clip first (dist.*), then the clips: "およそ1キロ先、" + "分岐を、" + "右方向です。"</summary>
    public const string TemplateCall = "call";
    /// <summary>The clips are whole sentences, said as they are</summary>
    public const string TemplateWhole = "whole";
    /// <summary>Clips before the destination, Short when it is reached</summary>
    public const string TemplateArrive = "arrive";

    public const string Fork = "br.fork";
    public const string Junction = "br.jct";
    public const string Toward = "br.toward";
    public const string Exit = "br.exit";
    public const string Entrance = "br.entrance";
    public const string Pa = "br.pa";
    public const string Left = "dir.left";
    public const string Right = "dir.right";
    public const string LeftMid = "dir.left_mid";
    public const string RightMid = "dir.right_mid";
    public const string Keep = "dir.keep";
    public const string KeepMid = "dir.keep_mid";
    public const string Center = "dir.center";
    /// <summary>At an intersection: 「交差点を、」, then 「左折です。」 or, before a sign, 「左折、」</summary>
    public const string Cross = "br.cross";
    public const string TurnLeft = "dir.turn_left";
    public const string TurnRight = "dir.turn_right";
    public const string TurnLeftMid = "dir.turn_left_mid";
    public const string TurnRightMid = "dir.turn_right_mid";
    public const string Straight = "dir.straight";
    public const string StraightMid = "dir.straight_mid";
    public const string BearLeft = "dir.bear_left";
    public const string BearRight = "dir.bear_right";
    public const string UTurn = "dir.uturn";
    public const string MergeFromLeft = "mg.from_left";
    public const string MergeFromRight = "mg.from_right";
    public const string MergeCaution = "mg.caution";
    public const string Join = "mg.join";
    public const string JoinLeft = "mg.join_left";
    public const string JoinRight = "mg.join_right";
    public const string JoinSoon = "mg.soon";
    public const string LaneDrop = "ln.reduce";
    public const string LaneDropLeft = "ln.reduce_left";
    public const string LaneDropRight = "ln.reduce_right";
    public const string TollAhead = "tg.ahead";
    public const string TollSoon = "tg.soon";
    public const string ArriveSoon = "ar.soon";
    public const string ArriveDone = "ar.done";
    public const string ArriveLeft = "ar.left";
    public const string ArriveRight = "ar.right";
    public const string Start = "sys.start";
    public const string StartCaution = "sys.caution";
    public const string NoRoute = "sys.no_route";
    public const string RemainingLead = "rem.lead";
    public const string EtaLead = "eta.lead";
    /// <summary>Prefix of the clip of a name on a sign: tw.&lt;name id&gt; ("銀座、")</summary>
    public const string TowardPrefix = "tw.";

    private static readonly int[] RemainingKm = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 15, 20, 25, 30, 40, 50];
    private static readonly int[] EtaMinutes = [1, 2, 3, 5, 10, 15, 20, 30, 40, 50, 60];

    /// <summary>Every fixed clip the server can name (names of places come from the annotation)</summary>
    public static IReadOnlyList<string> Fixed()
    {
        var all = new List<string>
        {
            Fork, Junction, Toward, Exit, Entrance, Pa, Left, Right, LeftMid, RightMid, Keep, KeepMid, Center, Cross, TurnLeft, TurnRight, TurnLeftMid, TurnRightMid,
            Straight, StraightMid, BearLeft, BearRight, UTurn, MergeFromLeft, MergeFromRight, MergeCaution,
            Join, JoinLeft, JoinRight, JoinSoon, LaneDrop, LaneDropLeft, LaneDropRight, TollAhead, TollSoon, ArriveSoon, ArriveDone, ArriveLeft, ArriveRight,
            Start, StartCaution, NoRoute, RemainingLead, EtaLead
        };
        foreach (int km in RemainingKm) all.Add($"rem.km.{km}");
        foreach (int minutes in EtaMinutes) all.Add($"eta.min.{minutes}");
        return all;
    }

    private static int Nearest(int[] values, float value)
    {
        int best = values[0];
        foreach (int v in values)
        {
            if (MathF.Abs(v - value) < MathF.Abs(best - value)) best = v;
        }

        return best;
    }

    /// <summary>"目的地まで、およそ12キロです。": the clip of the nearest distance there is one for; nothing under 500 m</summary>
    public static List<string> Remaining(float meters) => meters < 500 ? [] : [RemainingLead, $"rem.km.{Nearest(RemainingKm, meters / 1000)}"];

    /// <summary>"所要時間は、およそ15分です。"</summary>
    public static List<string> Eta(float seconds) => seconds < 30 ? [] : [EtaLead, $"eta.min.{Nearest(EtaMinutes, seconds / 60)}"];

    /// <summary>
    /// The clips of a manoeuvre: the full sentence, the short one of the last call, and a fallback of clips that the
    /// first voice pack has and that need no name (the script uses it when a clip of the sentence is missing).
    /// </summary>
    public static void Fill(NaviManoeuvre m)
    {
        // The end of a sentence ("右方向です。") and the same before a name or a sign ("右方向、")
        string? last = m.Side switch
        {
            ManoeuvreSide.Left => Left,
            ManoeuvreSide.Right => Right,
            ManoeuvreSide.Keep => Keep,
            ManoeuvreSide.Center => Center,
            _ => null
        };
        string? mid = m.Side switch
        {
            ManoeuvreSide.Left => LeftMid,
            ManoeuvreSide.Right => RightMid,
            ManoeuvreSide.Keep => KeepMid,
            _ => null
        };

        switch (m.Kind)
        {
            case ManoeuvreKind.Fork when last != null:
                string place = m.IsJunction ? Junction : Fork;
                m.Clips = [m.NameClip ?? place];
                if (m.Toward.Count > 0 && mid != null)
                {
                    m.Clips.Add(mid);
                    foreach (var name in m.Toward) m.Clips.Add(TowardPrefix + name.Id);
                    m.Clips.Add(Toward);
                }
                else
                {
                    m.Clips.Add(last);
                }

                m.Short = [last];
                m.Fallback = [place, m.Side == ManoeuvreSide.Center ? Keep : last];
                break;
            case ManoeuvreKind.Turn:
                FillTurn(m);
                break;
            case ManoeuvreKind.Enter when m.Side == ManoeuvreSide.Straight:
                // 「直進、入口です。」
                m.Clips = [StraightMid, m.NameClip ?? Entrance];
                m.Short = [StraightMid, m.NameClip ?? Entrance];
                break;
            case ManoeuvreKind.Exit or ManoeuvreKind.Pa or ManoeuvreKind.Enter when mid != null && last != null && m.Side is ManoeuvreSide.Left or ManoeuvreSide.Right:
                string what = m.Kind switch
                {
                    ManoeuvreKind.Exit => Exit,
                    ManoeuvreKind.Pa => Pa,
                    _ => Entrance
                };
                m.Clips = [mid, m.NameClip ?? what];
                m.Short = [mid, m.NameClip ?? what];
                // The first pack has no "入口です。"
                m.Fallback = m.Kind == ManoeuvreKind.Enter ? [last] : [mid, what];
                break;
            case ManoeuvreKind.Route:
                m.Clips = string.IsNullOrEmpty(m.Route?.Clip) ? [] : [m.Route.Clip];
                break;
            case ManoeuvreKind.Join:
                m.Clips = [m.Side switch
                {
                    ManoeuvreSide.Left => JoinLeft,
                    ManoeuvreSide.Right => JoinRight,
                    _ => Join
                }];
                m.Short = [JoinSoon];
                m.Fallback = [Join];
                break;
            case ManoeuvreKind.MergeCaution:
                m.Clips = [m.Side switch
                {
                    ManoeuvreSide.Left => MergeFromLeft,
                    ManoeuvreSide.Right => MergeFromRight,
                    _ => MergeCaution
                }];
                // The first pack has the two sides only
                m.Fallback = m.Clips[0] == MergeCaution ? [] : [m.Clips[0]];
                break;
            case ManoeuvreKind.LaneDrop:
                m.Clips = [m.Side switch
                {
                    ManoeuvreSide.Left => LaneDropLeft,
                    ManoeuvreSide.Right => LaneDropRight,
                    _ => LaneDrop
                }];
                break;
            case ManoeuvreKind.Toll:
                m.Clips = [TollAhead];
                m.Short = [TollSoon];
                break;
            case ManoeuvreKind.Arrive:
                m.Clips = [ArriveSoon];
                if (m.Side == ManoeuvreSide.Left) m.Clips.Add(ArriveLeft);
                if (m.Side == ManoeuvreSide.Right) m.Clips.Add(ArriveRight);
                m.Short = [ArriveDone];
                m.Fallback = [ArriveSoon];
                break;
        }
    }

    /// <summary>
    /// 「交差点を、左折です。」 (the intersection's name when it has one), 「交差点を、左折、渋谷、方面です。」 toward the
    /// signs; the last call is 「左折です。」 alone. A U-turn, and a street that parts without an intersection, are
    /// said without the place
    /// </summary>
    private static void FillTurn(NaviManoeuvre m)
    {
        string? last = m.Side switch
        {
            ManoeuvreSide.Left => TurnLeft,
            ManoeuvreSide.Right => TurnRight,
            ManoeuvreSide.BearLeft => BearLeft,
            ManoeuvreSide.BearRight => BearRight,
            ManoeuvreSide.Straight => Straight,
            ManoeuvreSide.UTurn => UTurn,
            _ => null
        };
        string? mid = m.Side switch
        {
            ManoeuvreSide.Left => TurnLeftMid,
            ManoeuvreSide.Right => TurnRightMid,
            ManoeuvreSide.BearLeft => LeftMid,
            ManoeuvreSide.BearRight => RightMid,
            ManoeuvreSide.Straight => StraightMid,
            _ => null
        };
        if (last == null) return;

        m.Clips = m.NameClip != null ? [m.NameClip] : m.IsJunction && m.Side != ManoeuvreSide.UTurn ? [Cross] : [];
        if (m.Toward.Count > 0 && mid != null)
        {
            m.Clips.Add(mid);
            foreach (var name in m.Toward) m.Clips.Add(TowardPrefix + name.Id);
            m.Clips.Add(Toward);
        }
        else
        {
            m.Clips.Add(last);
        }

        m.Short = [last];
        // The first pack has the two sides only: 「左方向です。」
        m.Fallback = m.Side switch
        {
            ManoeuvreSide.Left or ManoeuvreSide.BearLeft => [Left],
            ManoeuvreSide.Right or ManoeuvreSide.BearRight => [Right],
            _ => []
        };
    }
}
