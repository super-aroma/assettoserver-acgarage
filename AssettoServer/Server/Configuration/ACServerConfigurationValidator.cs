using System;
using FluentValidation;

namespace AssettoServer.Server.Configuration;

public class ACServerConfigurationValidator : AbstractValidator<ACServerConfiguration>
{
    // With another Url they are not used (a community server)
    private static bool OfficialRanking(RankingParams r) =>
        RankingParams.IsOfficialUrl(r.Url) && (!string.IsNullOrEmpty(r.ServerId) || !string.IsNullOrEmpty(r.Key) || !string.IsNullOrEmpty(r.Salt));

    /// <summary>An address HttpClient can send to: without a scheme ("acg.example.com") every request would throw</summary>
    private static bool HttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public ACServerConfigurationValidator()
    {
        RuleFor(cfg => cfg.Extra).ChildRules(extra =>
        {
            extra.RuleFor(x => x.ValidateDlcOwnership).NotNull();
            extra.RuleFor(x => x.ServerDescription).NotNull();
            extra.RuleFor(x => x.RainTrackGripReductionPercent).InclusiveBetween(0, 0.5);
            extra.RuleFor(x => x.EnablePlugins).NotNull();
            extra.RuleFor(x => x.IgnoreConfigurationErrors).NotNull();
            extra.RuleFor(x => x.UserGroups).NotNull();
            extra.RuleFor(x => x.BlacklistUserGroup).NotEmpty();
            extra.RuleFor(x => x.WhitelistUserGroup).NotEmpty();
            extra.RuleFor(x => x.AdminUserGroup).NotEmpty();
            // An official server trusts the Steam ID of a player for the central wallet: without Steam's check anyone could take another's
            extra.RuleFor(x => x.UseSteamAuth).Equal(true).When(x => x.Driving is { ClaimsOfficial: true })
                .WithMessage("An official ACGarage server (Driving.Enabled with Driving.Ranking) needs UseSteamAuth: true");
            extra.RuleFor(x => x.Driving).NotNull().ChildRules(driving =>
            {
                driving.RuleFor(d => d.DataFolder).NotEmpty();
                driving.RuleFor(d => d.Language).Must(l => l is "ja" or "en").WithMessage("Driving.Language must be ja or en");
                driving.RuleFor(d => d.Police).NotNull();
                driving.RuleFor(d => d.Courtesy).NotNull().ChildRules(courtesy =>
                {
                    courtesy.RuleFor(c => c.LetInBehindMeters).GreaterThan(0);
                    courtesy.RuleFor(c => c.CutInBrakingMs2).GreaterThan(0);
                    courtesy.RuleFor(c => c.CutInWatchSeconds).GreaterThanOrEqualTo(0);
                    courtesy.RuleFor(c => c.LetInMaxClosingKph).GreaterThanOrEqualTo(0);
                    courtesy.RuleFor(c => c.MadeWayAheadMeters).GreaterThan(0);
                    courtesy.RuleFor(c => c.MadeWayPassSeconds).GreaterThan(0);
                    courtesy.RuleFor(c => c.HazardMinSeconds).GreaterThanOrEqualTo(0).LessThanOrEqualTo(c => c.HazardMaxSeconds);
                    courtesy.RuleFor(c => c.HazardWithinSeconds).GreaterThan(0);
                    courtesy.RuleFor(c => c.ThankerPoints).GreaterThanOrEqualTo(0);
                    courtesy.RuleFor(c => c.ThankedPoints).GreaterThanOrEqualTo(0);
                    courtesy.RuleFor(c => c.ThankedMoney).GreaterThanOrEqualTo(0);
                    courtesy.RuleFor(c => c.AiThanksPoints).GreaterThanOrEqualTo(0);
                    courtesy.RuleFor(c => c.SamePairMinutes).GreaterThanOrEqualTo(0);
                    courtesy.RuleFor(c => c.MaxPerHour).GreaterThanOrEqualTo(0);
                    courtesy.RuleFor(c => c.MinSpeedKph).GreaterThanOrEqualTo(0);
                    courtesy.RuleFor(c => c.NoContactSeconds).GreaterThanOrEqualTo(0);
                });
                driving.RuleFor(d => d.Closures).NotNull().ChildRules(closures =>
                {
                    closures.RuleFor(c => c.BreakdownMinMinutes).GreaterThan(0).LessThanOrEqualTo(c => c.BreakdownMaxMinutes);
                    closures.RuleFor(c => c.RoadworksMinMinutes).GreaterThan(0).LessThanOrEqualTo(c => c.RoadworksMaxMinutes);
                    closures.RuleFor(c => c.IntervalMinMinutes).GreaterThan(0).LessThanOrEqualTo(c => c.IntervalMaxMinutes);
                    closures.RuleFor(c => c.MaxClosures).InclusiveBetween(1, 10);
                    closures.RuleFor(c => c.KmPerClosure).GreaterThan(0);
                    closures.RuleFor(c => c.MinSpacingMeters).GreaterThanOrEqualTo(0);
                    closures.RuleFor(c => c.AwayFromJunctionsMeters).GreaterThanOrEqualTo(0);
                    closures.RuleFor(c => c.MinRadiusMeters).GreaterThanOrEqualTo(0);
                    closures.RuleFor(c => c.StartAwayMeters).GreaterThanOrEqualTo(0);
                    closures.RuleFor(c => c.EndAwayMeters).GreaterThanOrEqualTo(0);
                    closures.RuleFor(c => c.EndMaxWaitMinutes).GreaterThanOrEqualTo(0);
                    // The cars leave the lane before it: at least the length of a lane change
                    closures.RuleFor(c => c.MergeBeforeMeters).GreaterThanOrEqualTo(100);
                    closures.RuleFor(c => c.PassMinKph).GreaterThan(0).LessThanOrEqualTo(c => c.PassMaxKph);
                    closures.RuleFor(c => c.NoticeMeters).GreaterThanOrEqualTo(0);
                    closures.RuleFor(c => c.PassBonusMaxKph).GreaterThan(0);
                    closures.RuleFor(c => c.PassBonusPoints).GreaterThanOrEqualTo(0);
                    closures.RuleFor(c => c.ShoulderMeters).InclusiveBetween(0, 2);
                });
                driving.RuleFor(d => d.Tiers).NotNull();
                driving.RuleFor(d => d.Ranking).NotNull().ChildRules(ranking =>
                {
                    ranking.RuleFor(r => r.Url).Must(HttpUrl).When(r => !string.IsNullOrWhiteSpace(r.Url))
                        .WithMessage("Driving.Ranking.Url must be an http or https address, e.g. https://acg.example.com");
                    // The Url alone lists the server in the server browser; with the ACGarage ranking server's Url a ServerId, Key or Salt makes an official server, which needs all three
                    ranking.RuleFor(r => r.ServerId).NotEmpty().When(OfficialRanking);
                    ranking.RuleFor(r => r.Key).MinimumLength(16).When(OfficialRanking);
                    ranking.RuleFor(r => r.Salt).MinimumLength(16).When(OfficialRanking);
                    ranking.RuleFor(r => r.UploadMinutes).GreaterThanOrEqualTo(1);
                });
                driving.RuleFor(d => d.Online).NotNull().ChildRules(online =>
                {
                    online.RuleFor(o => o.Kind).Must(k => k is "driving" or "timeattack" or "other").WithMessage("Driving.Online.Kind must be driving, timeattack or other");
                    online.RuleFor(o => o.Name).NotNull();
                });
            });

            extra.RuleFor(x => x.Navi).NotNull().ChildRules(navi =>
            {
                navi.RuleFor(n => n.Teleport).IsInEnum();
                navi.RuleFor(n => n.TeleportCooldownSeconds).GreaterThanOrEqualTo(0);
                navi.RuleFor(n => n.TeleportAfterContactSeconds).GreaterThanOrEqualTo(0);
                navi.RuleFor(n => n.TeleportGhostSeconds).InclusiveBetween(0, 30);
                navi.RuleFor(n => n.VoicePack).NotNull().Matches("^[A-Za-z0-9._-]*$").WithMessage("Navi.VoicePack is the name of a folder of navi/voice: letters, digits, '.', '_' and '-'");
                navi.RuleFor(n => n.VoiceBaseUrl).Must(u => string.IsNullOrEmpty(u) || HttpUrl(u)).WithMessage("Navi.VoiceBaseUrl must be empty or an http or https address");
                navi.RuleFor(n => n.RadioStations).NotNull();
                // The players' games open these addresses
                navi.RuleForEach(n => n.RadioStations).Must(s => s != null && HttpUrl(s.Url))
                    .WithMessage("Navi.RadioStations: every station needs a Url that is an http or https address");
                navi.RuleFor(n => n.TestStreams).NotNull();
                navi.RuleForEach(n => n.TestStreams).Must(s => s != null && HttpUrl(s.Url))
                    .WithMessage("Navi.TestStreams: every stream needs a Url that is an http or https address");
                navi.RuleFor(n => n.RadioRelay).IsInEnum();
                navi.RuleFor(n => n.RadioRelayFormat).IsInEnum();
                navi.RuleFor(n => n.RadioRelayFfmpeg).NotNull();
                navi.RuleFor(n => n.RadioRelayMp3Kbps).InclusiveBetween(32, 320);
                navi.RuleFor(n => n.RadioRelayMaxStations).InclusiveBetween(1, 32);
                navi.RuleFor(n => n.RadioRelayMaxListenersPerPlayer).InclusiveBetween(1, 4);
                navi.RuleFor(n => n.RadioRelayDenyHosts).NotNull();
                navi.RuleForEach(n => n.RadioRelayDenyHosts).Must(h => h != null && System.Text.RegularExpressions.Regex.IsMatch(h.Trim(), @"^[A-Za-z0-9*][A-Za-z0-9*.-]*$"))
                    .WithMessage("Navi.RadioRelayDenyHosts: every entry is a host name (example.com) or a pattern with * (*.example.com), without scheme, port or path");
            });

            extra.RuleFor(x => x.AiParams).ChildRules(aiParams =>
            {
                aiParams.RuleFor(ai => ai.MinSpawnDistancePoints).LessThanOrEqualTo(ai => ai.MaxSpawnDistancePoints);
                aiParams.RuleFor(ai => ai.MinAiSafetyDistanceMeters).LessThanOrEqualTo(ai => ai.MaxAiSafetyDistanceMeters);
                aiParams.RuleFor(ai => ai.MinSpawnProtectionTimeSeconds).LessThanOrEqualTo(ai => ai.MaxSpawnProtectionTimeSeconds);
                aiParams.RuleFor(ai => ai.MinCollisionStopTimeSeconds).LessThanOrEqualTo(ai => ai.MaxCollisionStopTimeSeconds);
                aiParams.RuleFor(ai => ai.MaxSpeedVariationPercent).InclusiveBetween(0, 1);
                aiParams.RuleFor(ai => ai.DefaultAcceleration).GreaterThan(0);
                aiParams.RuleFor(ai => ai.DefaultDeceleration).GreaterThan(0);
                aiParams.RuleFor(ai => ai.NamePrefix).NotNull();
                aiParams.RuleFor(ai => ai.IgnoreObstaclesAfterSeconds).GreaterThanOrEqualTo(0);
                aiParams.RuleFor(ai => ai.HourlyTrafficDensity)
                    .Must(htd => htd?.Count == 24)
                    .When(ai => ai.HourlyTrafficDensity != null)
                    .WithMessage("HourlyTrafficDensity must have exactly 24 entries");
                aiParams.RuleFor(ai => ai.CarSpecificOverrides).NotNull();
                aiParams.RuleFor(ai => ai.AiBehaviorUpdateIntervalHz).GreaterThan(0);
                aiParams.RuleFor(ai => ai.LaneCountSpecificOverrides).NotNull();
                aiParams.RuleFor(ai => ai.YieldToPlayers).NotNull();
                aiParams.RuleFor(ai => ai.DriverTypes).NotNull();
                aiParams.RuleFor(ai => ai.FollowingModel).IsInEnum();
                aiParams.RuleFor(ai => ai.Acc).NotNull().ChildRules(acc =>
                {
                    acc.RuleFor(a => a.MinTimeHeadwaySeconds).GreaterThan(0).LessThanOrEqualTo(a => a.MaxTimeHeadwaySeconds);
                    acc.RuleFor(a => a.MinStandstillGapMeters).GreaterThan(0).LessThanOrEqualTo(a => a.MaxStandstillGapMeters);
                    acc.RuleFor(a => a.MinAccelerationFactor).GreaterThan(0).LessThanOrEqualTo(a => a.MaxAccelerationFactor);
                    acc.RuleFor(a => a.MinComfortableDecelerationMs2).GreaterThan(0).LessThanOrEqualTo(a => a.MaxComfortableDecelerationMs2);
                    acc.RuleFor(a => a.AccelerationExponent).GreaterThan(0);
                    acc.RuleFor(a => a.Coolness).InclusiveBetween(0, 1);
                    acc.RuleFor(a => a.DesiredSpeedVariationPercent).InclusiveBetween(0, 1);
                    acc.RuleFor(a => a.MinLookaheadMeters).GreaterThan(0);
                    acc.RuleFor(a => a.LookaheadSeconds).GreaterThanOrEqualTo(0);
                    acc.RuleFor(a => a.BrakeLightsOffDecelerationMs2).GreaterThanOrEqualTo(0).LessThanOrEqualTo(a => a.BrakeLightsOnDecelerationMs2);
                    acc.RuleFor(a => a.PlayerHalfWidthMeters).GreaterThanOrEqualTo(0);
                    acc.RuleFor(a => a.DefaultVehicleLengthMeters).GreaterThanOrEqualTo(0);
                    acc.RuleFor(a => a.LaneSpeedFractions).NotNull();
                    acc.RuleForEach(a => a.LaneSpeedFractions)
                        .Must(kv => kv.Key > 0 && kv.Value != null && kv.Value.Count == kv.Key)
                        .WithMessage("LaneSpeedFractions: every entry must have as many values as its number of lanes");
                });
                aiParams.RuleFor(ai => ai.Merges).NotNull().ChildRules(merges =>
                {
                    merges.RuleFor(m => m.ZoneDistanceMeters).GreaterThan(0);
                    merges.RuleFor(m => m.SafeDecelerationMs2).GreaterThan(0).LessThanOrEqualTo(m => m.AbortDecelerationMs2);
                    merges.RuleFor(m => m.PlayerSafeDecelerationMs2).GreaterThan(0);
                    merges.RuleFor(m => m.AggressivePlayerSafeDecelerationMs2).GreaterThan(0);
                    merges.RuleFor(m => m.PatienceSeconds).GreaterThanOrEqualTo(0);
                    merges.RuleFor(m => m.PatienceRampSeconds).GreaterThan(0);
                    merges.RuleFor(m => m.RampSpawnShare).InclusiveBetween(0, 1);
                    merges.RuleFor(m => m.RampSpawnMinAheadMeters).GreaterThanOrEqualTo(0).LessThanOrEqualTo(m => m.RampSpawnMaxAheadMeters);
                    merges.RuleFor(m => m.RampSpawnMinBeforeMergeMeters).GreaterThanOrEqualTo(0).LessThanOrEqualTo(m => m.RampSpawnMaxBeforeMergeMeters);
                    merges.RuleFor(m => m.RampSpawnIntervalSeconds).GreaterThanOrEqualTo(0);
                });
                aiParams.RuleForEach(ai => ai.LaneCountSpecificOverrides).ChildRules(overrides =>
                {
                    overrides.RuleFor(o => o.Key).GreaterThan(0);
                    overrides.RuleFor(o => o.Value.MinAiSafetyDistanceMeters).LessThanOrEqualTo(o => o.Value.MaxAiSafetyDistanceMeters);
                });
            });
        });

        RuleFor(cfg => cfg.Server).ChildRules(server =>
        {
            server.RuleFor(s => s.AdminPassword).NotEmpty().MinimumLength(8);
            server.RuleFor(s => s.Track).NotEmpty();
            server.RuleFor(s => s.TrackConfig).NotNull();
            server.RuleFor(s => s.FuelConsumptionRate).GreaterThanOrEqualTo(0);
            server.RuleFor(s => s.MechanicalDamageRate).GreaterThanOrEqualTo(0);
            server.RuleFor(s => s.TyreConsumptionRate).GreaterThanOrEqualTo(0);
            server.RuleFor(s => s.LegalTyres).NotNull();
            server.RuleFor(s => s.WelcomeMessagePath).NotNull();
            server.RuleFor(s => s.TimeOfDayMultiplier).GreaterThanOrEqualTo(0);

            server.RuleForEach(s => s.Weathers).ChildRules(weather =>
            {
                weather.RuleFor(w => w.BaseTemperatureAmbient).GreaterThanOrEqualTo(0);
                weather.RuleFor(w => w.WindBaseSpeedMin).LessThanOrEqualTo(w => w.WindBaseSpeedMax);
            });

            server.RuleFor(s => s.DynamicTrack).NotNull().ChildRules(dynTrack =>
            {
                dynTrack.RuleFor(d => d.BaseGrip).InclusiveBetween(0, 1);
            });
        });

        RuleFor(cfg => cfg.EntryList).ChildRules(entryList =>
        {
            entryList.RuleForEach(el => el.Cars).ChildRules(car =>
            {
                car.RuleFor(c => c.Model).NotNull();
                car.RuleFor(c => c.Guid).NotNull();
            });
        });
    }
}
