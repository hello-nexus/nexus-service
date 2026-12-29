using Nexus.Service.Calendar.Ics;
using static Nexus.Service.Tests.Calendar.IcsTestHelpers;

namespace Nexus.Service.Tests.Calendar;

/// <summary>
/// The service builds with InvariantGlobalization, which on Windows drops the ICU
/// IANA/Windows id conversion. These assert the resolver reaches a real zone for
/// both id dialects without relying on that conversion. They run on whatever host
/// executes the suite; the Windows-specific answer needs a run on Windows.
/// </summary>
public sealed class IcsZoneTests
{
    [Theory]
    [InlineData("America/New_York", -4.0)]
    [InlineData("Eastern Standard Time", -4.0)]
    [InlineData("Europe/Berlin", 2.0)]
    [InlineData("W. Europe Standard Time", 2.0)]
    [InlineData("Asia/Tokyo", 9.0)]
    [InlineData("Tokyo Standard Time", 9.0)]
    [InlineData("Australia/Sydney", 10.0)]
    [InlineData("AUS Eastern Standard Time", 10.0)]
    [InlineData("Asia/Kolkata", 5.5)]
    [InlineData("India Standard Time", 5.5)]
    [InlineData("America/Phoenix", -7.0)]
    [InlineData("US Mountain Standard Time", -7.0)]
    public void Both_id_dialects_resolve_without_falling_back_to_the_local_zone(string tzid, double julyOffsetHours)
    {
        var resolver = new IcsZoneResolver(new IcsFeed());

        var utc = resolver.Resolve(tzid).LocalToUtcMs(new DateTime(2026, 7, 1, 12, 0, 0));

        Assert.Equal(0, resolver.Fallbacks);
        Assert.Equal(Ms(2026, 7, 1, 12) - (long)(julyOffsetHours * 3_600_000), utc);
    }

    [Fact]
    public void Every_mapped_windows_zone_resolves_on_this_host()
    {
        var failures = new List<string>();
        foreach (var id in WindowsZoneMap.WindowsIds)
        {
            var resolver = new IcsZoneResolver(new IcsFeed());
            resolver.Resolve(id);
            if (resolver.Fallbacks != 0)
            {
                failures.Add(id);
            }
        }

        Assert.Empty(failures);
    }

    [Theory]
    [InlineData("US Eastern Standard Time", "America/Indiana/Indianapolis")]
    [InlineData("FLE Standard Time", "Europe/Kyiv")]
    [InlineData("Nepal Standard Time", "Asia/Kathmandu")]
    [InlineData("Myanmar Standard Time", "Asia/Yangon")]
    public void Renamed_zones_offer_both_the_legacy_and_current_iana_id(string windowsId, string currentIana)
    {
        Assert.Contains(currentIana, WindowsZoneMap.ToIanaCandidates(windowsId));
    }

    [Fact]
    public void Primary_iana_ids_round_trip_to_their_windows_id()
    {
        foreach (var id in WindowsZoneMap.WindowsIds)
        {
            Assert.Equal(id, WindowsZoneMap.ToWindows(WindowsZoneMap.ToIana(id)!), ignoreCase: true);
        }
    }

    [Fact]
    public void Unknown_zone_with_no_vtimezone_falls_back_and_is_counted()
    {
        var resolver = new IcsZoneResolver(new IcsFeed());

        resolver.Resolve("Mars/Olympus_Mons");

        Assert.Equal(1, resolver.Fallbacks);
    }

    [Fact]
    public void Floating_time_uses_the_feeds_default_zone()
    {
        var ics = IcsFixtures.Wrap("X-WR-TIMEZONE:Asia/Tokyo", IcsFixtures.Event("UID:a", "SUMMARY:A", "DTSTART:20260701T120000", "DTEND:20260701T130000"));

        var events = Expand(ics, Ms(2026, 6, 30), Ms(2026, 7, 2));

        Assert.Equal(Ms(2026, 7, 1, 3), Assert.Single(events).Start);
    }

    [Fact]
    public void Utc_designator_wins_over_any_zone()
    {
        var resolver = new IcsZoneResolver(new IcsFeed { DefaultTz = "Asia/Tokyo" });

        Assert.Equal(Ms(2026, 7, 1, 12), resolver.Resolve("UTC").LocalToUtcMs(new DateTime(2026, 7, 1, 12, 0, 0)));
    }

    private static readonly TimeZoneInfo OldPacificZone = TimeZoneInfo.CreateCustomTimeZone(
        "Pacific Standard Time",
        TimeSpan.FromHours(-8),
        "Pacific Standard Time",
        "Pacific Standard Time",
        "Pacific Daylight Time",
        new[]
        {
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                new DateTime(2007, 1, 1),
                DateTime.MaxValue.Date,
                TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday)),
        });

    private static readonly TimeZoneInfo FixedUtcMinus7Zone = TimeZoneInfo.CreateCustomTimeZone(
        "British Columbia Standard Time",
        TimeSpan.FromHours(-7),
        "Pacific Time (British Columbia)",
        "Pacific Time");

    private static DateTime DisplayIn(long utcMs, TimeZoneInfo displayZone) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(utcMs).UtcDateTime, displayZone);

    [Fact]
    public void Vancouver_feed_with_vtimezone_displays_at_10am_even_when_host_tzdata_has_old_pst_rules()
    {
        var feed = IcsParser.Parse(IcsFixtures.GoogleVancouver);
        var resolver = new IcsZoneResolver(
            feed,
            findSystemZone: id => id == "America/Vancouver" ? OldPacificZone : null,
            localZone: FixedUtcMinus7Zone);
        var events = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();

        IcsEventExpander.Expand(feed, "cal-bc", Ms(2026, 12, 14), Ms(2026, 12, 15), events, resolver);

        var standup = Assert.Single(events, e => e.Title == "BC Standup");
        var single = Assert.Single(events, e => e.Title == "BC Single");
        Assert.Equal(Ms(2026, 12, 14, 17), standup.Start);
        Assert.Equal(new DateTime(2026, 12, 14, 10, 0, 0), DisplayIn(standup.Start, FixedUtcMinus7Zone));
        Assert.Equal(Ms(2026, 12, 14, 17), single.Start);
        Assert.Equal(new DateTime(2026, 12, 14, 10, 0, 0), DisplayIn(single.Start, FixedUtcMinus7Zone));
    }

    [Fact]
    public void Vancouver_feed_without_vtimezone_on_windows_invariant_mode_uses_bc_zone_not_pacific_standard_time()
    {
        var ics = IcsFixtures.Wrap(
            "X-WR-TIMEZONE:America/Vancouver",
            IcsFixtures.Event(
                "UID:bc-1",
                "SUMMARY:BC Standup",
                "DTSTART;TZID=America/Vancouver:20261214T100000",
                "DTEND;TZID=America/Vancouver:20261214T110000"));
        var feed = IcsParser.Parse(ics);
        var resolver = new IcsZoneResolver(
            feed,
            findSystemZone: id => id switch
            {
                "Pacific Standard Time" => OldPacificZone,
                "British Columbia Standard Time" => FixedUtcMinus7Zone,
                _ => null,
            },
            localZone: FixedUtcMinus7Zone);
        var events = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();

        IcsEventExpander.Expand(feed, "cal-bc", Ms(2026, 12, 14), Ms(2026, 12, 15), events, resolver);

        var standup = Assert.Single(events);
        Assert.Equal(Ms(2026, 12, 14, 17), standup.Start);
        Assert.Equal(new DateTime(2026, 12, 14, 10, 0, 0), DisplayIn(standup.Start, FixedUtcMinus7Zone));
    }

    [Fact]
    public void Vancouver_feed_with_vtimezone_on_unpatched_windows_still_displays_at_10am_even_in_future_years()
    {
        var feed = IcsParser.Parse(IcsFixtures.GoogleVancouver);
        var resolver = new IcsZoneResolver(
            feed,
            findSystemZone: id => id == "Pacific Standard Time" ? OldPacificZone : null,
            localZone: FixedUtcMinus7Zone);
        var events = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();

        // Query well after the non-recurring permanent observance onset to verify static transitions persist.
        IcsEventExpander.Expand(feed, "cal-bc", Ms(2028, 12, 11), Ms(2028, 12, 12), events, resolver);

        var standup = Assert.Single(events, e => e.Title == "BC Standup");
        Assert.Equal(Ms(2028, 12, 11, 17), standup.Start);
        Assert.Equal(new DateTime(2028, 12, 11, 10, 0, 0), DisplayIn(standup.Start, FixedUtcMinus7Zone));
    }

    [Fact]
    public void Vtimezone_ending_dst_via_until_without_trailing_observance_holds_final_offset_in_later_years()
    {
        var ics = IcsFixtures.Wrap(
            "BEGIN:VTIMEZONE\r\n" +
            "TZID:America/Vancouver\r\n" +
            "BEGIN:DAYLIGHT\r\nTZOFFSETFROM:-0800\r\nTZOFFSETTO:-0700\r\nDTSTART:20070311T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU;UNTIL=20260308T100000Z\r\nEND:DAYLIGHT\r\n" +
            "BEGIN:STANDARD\r\nTZOFFSETFROM:-0700\r\nTZOFFSETTO:-0800\r\nDTSTART:20071104T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU;UNTIL=20251102T090000Z\r\nEND:STANDARD\r\n" +
            "END:VTIMEZONE",
            IcsFixtures.Event(
                "UID:bc-until",
                "SUMMARY:BC Standup",
                "DTSTART;TZID=America/Vancouver:20281214T100000",
                "DTEND;TZID=America/Vancouver:20281214T110000"));
        var feed = IcsParser.Parse(ics);
        var resolver = new IcsZoneResolver(feed, findSystemZone: _ => null, localZone: FixedUtcMinus7Zone);
        var events = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();

        IcsEventExpander.Expand(feed, "cal-bc", Ms(2028, 12, 14), Ms(2028, 12, 15), events, resolver);

        Assert.Equal(Ms(2028, 12, 14, 17), Assert.Single(events).Start);
    }

    [Fact]
    public void Vtimezone_ending_dst_via_count_holds_final_offset_in_later_years()
    {
        var ics = IcsFixtures.Wrap(
            "BEGIN:VTIMEZONE\r\n" +
            "TZID:America/Vancouver\r\n" +
            "BEGIN:DAYLIGHT\r\nTZOFFSETFROM:-0800\r\nTZOFFSETTO:-0700\r\nDTSTART:20200308T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU;COUNT=7\r\nEND:DAYLIGHT\r\n" +
            "BEGIN:STANDARD\r\nTZOFFSETFROM:-0700\r\nTZOFFSETTO:-0800\r\nDTSTART:20201101T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU;COUNT=6\r\nEND:STANDARD\r\n" +
            "END:VTIMEZONE",
            IcsFixtures.Event(
                "UID:bc-count",
                "SUMMARY:BC Standup",
                "DTSTART;TZID=America/Vancouver:20281214T100000",
                "DTEND;TZID=America/Vancouver:20281214T110000"));
        var feed = IcsParser.Parse(ics);
        var resolver = new IcsZoneResolver(feed, findSystemZone: _ => null, localZone: FixedUtcMinus7Zone);
        var events = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();

        IcsEventExpander.Expand(feed, "cal-bc", Ms(2028, 12, 14), Ms(2028, 12, 15), events, resolver);

        Assert.Equal(Ms(2028, 12, 14, 17), Assert.Single(events).Start);
    }

    [Fact]
    public void Vtimezone_until_in_utc_is_converted_to_local_wall_time_for_positive_offset_zones()
    {
        var ics = IcsFixtures.Wrap(
            "BEGIN:VTIMEZONE\r\n" +
            "TZID:Test/Positive\r\n" +
            "BEGIN:DAYLIGHT\r\nTZOFFSETFROM:+1000\r\nTZOFFSETTO:+1100\r\nDTSTART:20200308T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU;UNTIL=20260307T160000Z\r\nEND:DAYLIGHT\r\n" +
            "BEGIN:STANDARD\r\nTZOFFSETFROM:+1100\r\nTZOFFSETTO:+1000\r\nDTSTART:20201004T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=1SU;UNTIL=20251004T150000Z\r\nEND:STANDARD\r\n" +
            "END:VTIMEZONE",
            IcsFixtures.Event(
                "UID:pos-1",
                "SUMMARY:Pos",
                "DTSTART;TZID=Test/Positive:20260601T120000",
                "DTEND;TZID=Test/Positive:20260601T130000"));
        var feed = IcsParser.Parse(ics);
        var resolver = new IcsZoneResolver(feed, findSystemZone: _ => null, localZone: FixedUtcMinus7Zone);
        var events = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();

        IcsEventExpander.Expand(feed, "cal-pos", Ms(2026, 6, 1), Ms(2026, 6, 2), events, resolver);

        Assert.Equal(Ms(2026, 6, 1, 1), Assert.Single(events).Start);
    }

    [Theory]
    [InlineData("America/Vancouver", "British Columbia Standard Time", "Pacific Standard Time")]
    [InlineData("Canada/Pacific", "British Columbia Standard Time", "Pacific Standard Time")]
    [InlineData("America/Edmonton", "Alberta Standard Time", "Mountain Standard Time")]
    [InlineData("America/Inuvik", "Alberta Standard Time", "Mountain Standard Time")]
    [InlineData("America/Yellowknife", "Alberta Standard Time", "Mountain Standard Time")]
    [InlineData("America/Winnipeg", "Manitoba Standard Time", "Central Standard Time")]
    [InlineData("America/Rainy_River", "Manitoba Standard Time", "Central Standard Time")]
    public void Canadian_permanent_time_zones_map_to_new_windows_id_with_legacy_fallback(string ianaId, string newWindowsId, string legacyWindowsId)
    {
        Assert.Equal(newWindowsId, WindowsZoneMap.ToWindows(ianaId));
        Assert.Equal(new[] { newWindowsId, legacyWindowsId }, WindowsZoneMap.ToWindowsCandidates(ianaId));
    }

    [Fact]
    public void Unpatched_windows_without_vtimezone_falls_back_to_legacy_windows_zone_not_local_clock()
    {
        var ics = IcsFixtures.Wrap(
            "X-WR-TIMEZONE:America/Vancouver",
            IcsFixtures.Event(
                "UID:bc-unpatched",
                "SUMMARY:BC Standup",
                "DTSTART;TZID=America/Vancouver:20261214T100000",
                "DTEND;TZID=America/Vancouver:20261214T110000"));
        var feed = IcsParser.Parse(ics);
        var tokyoLocal = TimeZoneInfo.CreateCustomTimeZone("Tokyo Standard Time", TimeSpan.FromHours(9), "Tokyo", "Tokyo");
        var resolver = new IcsZoneResolver(
            feed,
            findSystemZone: id => id == "Pacific Standard Time" ? OldPacificZone : null,
            localZone: tokyoLocal);
        var events = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();

        IcsEventExpander.Expand(feed, "cal-bc", Ms(2026, 12, 14), Ms(2026, 12, 15), events, resolver);

        Assert.Equal(0, resolver.Fallbacks);
        Assert.Equal(Ms(2026, 12, 14, 18), Assert.Single(events).Start);
    }

    [Fact]
    public void Unpatched_windows_resolves_new_windows_tzid_through_legacy_fallback_not_local_clock()
    {
        var ics = IcsFixtures.Wrap(
            IcsFixtures.Event(
                "UID:bc-win-unpatched",
                "SUMMARY:BC Outlook",
                "DTSTART;TZID=British Columbia Standard Time:20261214T100000",
                "DTEND;TZID=British Columbia Standard Time:20261214T110000"));
        var feed = IcsParser.Parse(ics);
        var tokyoLocal = TimeZoneInfo.CreateCustomTimeZone("Tokyo Standard Time", TimeSpan.FromHours(9), "Tokyo", "Tokyo");
        var resolver = new IcsZoneResolver(
            feed,
            findSystemZone: id => id == "Pacific Standard Time" ? OldPacificZone : null,
            localZone: tokyoLocal);
        var events = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();

        IcsEventExpander.Expand(feed, "cal-bc", Ms(2026, 12, 14), Ms(2026, 12, 15), events, resolver);

        Assert.Equal(0, resolver.Fallbacks);
        Assert.Equal(Ms(2026, 12, 14, 18), Assert.Single(events).Start);
    }

    [Fact]
    public void Vtimezone_with_missing_or_unparseable_offsets_falls_through_to_host_zone()
    {
        var ics = IcsFixtures.Wrap(
            "BEGIN:VTIMEZONE\r\n" +
            "TZID:America/Vancouver\r\n" +
            "BEGIN:STANDARD\r\nTZOFFSETFROM:invalid\r\nDTSTART:20261101T020000\r\nEND:STANDARD\r\n" +
            "END:VTIMEZONE",
            IcsFixtures.Event(
                "UID:bc-bad-offset",
                "SUMMARY:BC Standup",
                "DTSTART;TZID=America/Vancouver:20261214T100000",
                "DTEND;TZID=America/Vancouver:20261214T110000"));
        var feed = IcsParser.Parse(ics);
        var resolver = new IcsZoneResolver(
            feed,
            findSystemZone: id => id == "America/Vancouver" ? FixedUtcMinus7Zone : null,
            localZone: OldPacificZone);
        var events = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();

        IcsEventExpander.Expand(feed, "cal-bc", Ms(2026, 12, 14), Ms(2026, 12, 15), events, resolver);

        Assert.Equal(Ms(2026, 12, 14, 17), Assert.Single(events).Start);
    }

    [Fact]
    public void Vtimezone_with_unsupported_rrule_falls_through_to_host_zone()
    {
        var ics = IcsFixtures.Wrap(
            "BEGIN:VTIMEZONE\r\n" +
            "TZID:America/Vancouver\r\n" +
            "BEGIN:STANDARD\r\nTZOFFSETFROM:-0700\r\nTZOFFSETTO:-0800\r\nDTSTART:20200101T020000\r\nRRULE:FREQ=HOURLY;INTERVAL=1\r\nEND:STANDARD\r\n" +
            "END:VTIMEZONE",
            IcsFixtures.Event(
                "UID:bc-bad-rrule",
                "SUMMARY:BC Standup",
                "DTSTART;TZID=America/Vancouver:20261214T100000",
                "DTEND;TZID=America/Vancouver:20261214T110000"));
        var feed = IcsParser.Parse(ics);
        var resolver = new IcsZoneResolver(
            feed,
            findSystemZone: id => id == "America/Vancouver" ? FixedUtcMinus7Zone : null,
            localZone: OldPacificZone);
        var events = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();

        IcsEventExpander.Expand(feed, "cal-bc", Ms(2026, 12, 14), Ms(2026, 12, 15), events, resolver);

        Assert.Equal(Ms(2026, 12, 14, 17), Assert.Single(events).Start);
    }

    [Fact]
    public void Outlook_vtimezone_takes_precedence_over_a_conflicting_host_zone()
    {
        var feed = IcsParser.Parse(IcsFixtures.Outlook);
        var wrongHostZone = TimeZoneInfo.CreateCustomTimeZone("Eastern Standard Time", TimeSpan.FromHours(3), "Wrong", "Wrong");
        var resolver = new IcsZoneResolver(
            feed,
            findSystemZone: id => id == "Eastern Standard Time" ? wrongHostZone : null,
            localZone: wrongHostZone);
        var events = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();

        IcsEventExpander.Expand(feed, "cal-outlook", Ms(2026, 11, 1), Ms(2027, 4, 1), events, resolver);

        var planning = events.Where(e => e.Title == "Planning").ToList();
        Assert.Equal(
            new[] { Ms(2026, 11, 17, 19, 30), Ms(2026, 12, 15, 19, 30), Ms(2027, 1, 19, 19, 30), Ms(2027, 2, 16, 19, 30), Ms(2027, 3, 16, 18, 30) },
            Starts(planning));
    }

    [Fact]
    public void Vtimezone_handles_spring_forward_gap_and_fall_back_overlap()
    {
        var feed = IcsParser.Parse(IcsFixtures.Wrap(IcsFixtures.CustomZone));
        var zone = new IcsZoneResolver(feed, findSystemZone: _ => null).Resolve("Nexus Test Zone");

        // Spring-forward gap: wall time inside the skipped hour shifts forward by the transition delta,
        // and an instant just before the gap maps to the pre-transition wall time.
        Assert.Equal(Ms(2026, 3, 29, 1, 30), zone.LocalToUtcMs(new DateTime(2026, 3, 29, 2, 30, 0)));
        Assert.Equal(new DateTime(2026, 3, 29, 1, 30, 0), zone.UtcMsToLocal(Ms(2026, 3, 29, 0, 30)));

        // Fall-back overlap: wall time inside the repeated hour resolves to the standard offset
        // (matching TimeZoneInfo), both UTC passes map back to the repeated wall time, and times
        // after the transition stay on the standard offset.
        var fallBackUtc = zone.LocalToUtcMs(new DateTime(2026, 10, 25, 2, 30, 0));
        Assert.Equal(Ms(2026, 10, 25, 1, 30), fallBackUtc);
        Assert.Equal(new DateTime(2026, 10, 25, 2, 30, 0), zone.UtcMsToLocal(Ms(2026, 10, 25, 0, 30)));
        Assert.Equal(new DateTime(2026, 10, 25, 2, 30, 0), zone.UtcMsToLocal(fallBackUtc));
        Assert.Equal(Ms(2026, 10, 25, 2, 30), zone.LocalToUtcMs(new DateTime(2026, 10, 25, 3, 30, 0)));
    }
}
