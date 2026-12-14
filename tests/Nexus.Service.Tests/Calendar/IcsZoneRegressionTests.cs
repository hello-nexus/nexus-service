using Nexus.Service.Calendar.Ics;
using static Nexus.Service.Tests.Calendar.IcsTestHelpers;

namespace Nexus.Service.Tests.Calendar;

/// <summary>
/// Parity tests ensuring non-BC feeds resolve identically to host TimeZoneInfo rules
/// across DST transitions, provider VTIMEZONE dialects, missing/malformed zones, and all-day events.
/// </summary>
public sealed class IcsZoneRegressionTests
{
    private static TimeZoneInfo ResolveHostZone(string tzid)
    {
        if (TryFind(tzid) is { } direct)
        {
            return direct;
        }
        foreach (var candidate in WindowsZoneMap.ToIanaCandidates(tzid))
        {
            if (TryFind(candidate) is { } iana)
            {
                return iana;
            }
        }
        foreach (var candidate in WindowsZoneMap.ToWindowsCandidates(tzid))
        {
            if (TryFind(candidate) is { } win)
            {
                return win;
            }
        }
        throw new TimeZoneNotFoundException(tzid);
    }

    private static TimeZoneInfo? TryFind(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException)
        {
            return null;
        }
        catch (InvalidTimeZoneException)
        {
            return null;
        }
    }

    private static long ExpectedHostUtcMs(string tzid, DateTime local) =>
        new TimeZoneInfoZone(ResolveHostZone(tzid)).LocalToUtcMs(local);

    private static string GoogleNorthAmericaVtz(string tzid, string stdOffset, string dstOffset) =>
        "BEGIN:VTIMEZONE\r\n" +
        $"TZID:{tzid}\r\n" +
        $"X-LIC-LOCATION:{tzid}\r\n" +
        $"BEGIN:DAYLIGHT\r\nTZOFFSETFROM:{stdOffset}\r\nTZOFFSETTO:{dstOffset}\r\nDTSTART:19700308T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU\r\nEND:DAYLIGHT\r\n" +
        $"BEGIN:STANDARD\r\nTZOFFSETFROM:{dstOffset}\r\nTZOFFSETTO:{stdOffset}\r\nDTSTART:19701101T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU\r\nEND:STANDARD\r\n" +
        "END:VTIMEZONE";

    private static string GoogleFixedVtz(string tzid, string offset) =>
        "BEGIN:VTIMEZONE\r\n" +
        $"TZID:{tzid}\r\n" +
        $"X-LIC-LOCATION:{tzid}\r\n" +
        $"BEGIN:STANDARD\r\nTZOFFSETFROM:{offset}\r\nTZOFFSETTO:{offset}\r\nDTSTART:19700101T000000\r\nEND:STANDARD\r\n" +
        "END:VTIMEZONE";

    private static string GoogleEuropeVtz(string tzid, string stdOffset, string dstOffset, string springHour, string fallHour) =>
        "BEGIN:VTIMEZONE\r\n" +
        $"TZID:{tzid}\r\n" +
        $"X-LIC-LOCATION:{tzid}\r\n" +
        $"BEGIN:DAYLIGHT\r\nTZOFFSETFROM:{stdOffset}\r\nTZOFFSETTO:{dstOffset}\r\nDTSTART:19700329T{springHour}0000\r\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU\r\nEND:DAYLIGHT\r\n" +
        $"BEGIN:STANDARD\r\nTZOFFSETFROM:{dstOffset}\r\nTZOFFSETTO:{stdOffset}\r\nDTSTART:19701025T{fallHour}0000\r\nRRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU\r\nEND:STANDARD\r\n" +
        "END:VTIMEZONE";

    [Theory]
    [InlineData("America/Los_Angeles", "-0800", "-0700")]
    [InlineData("America/Denver", "-0700", "-0600")]
    [InlineData("America/Chicago", "-0600", "-0500")]
    [InlineData("America/New_York", "-0500", "-0400")]
    [InlineData("America/Halifax", "-0400", "-0300")]
    public void North_american_dst_zones_match_host_rules_across_both_transitions(string tzid, string stdOffset, string dstOffset)
    {
        var vtz = GoogleNorthAmericaVtz(tzid, stdOffset, dstOffset);
        var samples = new[]
        {
            new DateTime(2026, 3, 8, 1, 30, 0),
            new DateTime(2026, 3, 8, 2, 30, 0),
            new DateTime(2026, 3, 8, 3, 30, 0),
            new DateTime(2026, 7, 15, 10, 0, 0),
            new DateTime(2026, 11, 1, 0, 30, 0),
            new DateTime(2026, 11, 1, 1, 30, 0),
            new DateTime(2026, 11, 1, 2, 30, 0),
        };

        var components = new List<string> { $"X-WR-TIMEZONE:{tzid}", vtz };
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            var e = s.AddHours(1);
            components.Add(IcsFixtures.Event(
                $"UID:na-{i}",
                $"SUMMARY:S{i}",
                $"DTSTART;TZID={tzid}:{s:yyyyMMdd'T'HHmmss}",
                $"DTEND;TZID={tzid}:{e:yyyyMMdd'T'HHmmss}"));
        }
        components.Add(IcsFixtures.Event(
            "UID:na-weekly-spring",
            "SUMMARY:WeeklySpring",
            $"DTSTART;TZID={tzid}:20260301T090000",
            $"DTEND;TZID={tzid}:20260301T100000",
            "RRULE:FREQ=WEEKLY;COUNT=3"));
        components.Add(IcsFixtures.Event(
            "UID:na-weekly-fall",
            "SUMMARY:WeeklyFall",
            $"DTSTART;TZID={tzid}:20261025T090000",
            $"DTEND;TZID={tzid}:20261025T100000",
            "RRULE:FREQ=WEEKLY;COUNT=3"));

        var events = Expand(IcsFixtures.Wrap(components.ToArray()), Ms(2026, 1, 1), Ms(2027, 1, 1));

        for (var i = 0; i < samples.Length; i++)
        {
            var ev = Assert.Single(events, x => x.Title == $"S{i}");
            Assert.Equal(ExpectedHostUtcMs(tzid, samples[i]), ev.Start);
        }
        var springWeekly = events.Where(x => x.Title == "WeeklySpring").OrderBy(x => x.Start).ToList();
        Assert.Equal(
            new[] { ExpectedHostUtcMs(tzid, new DateTime(2026, 3, 1, 9, 0, 0)), ExpectedHostUtcMs(tzid, new DateTime(2026, 3, 8, 9, 0, 0)), ExpectedHostUtcMs(tzid, new DateTime(2026, 3, 15, 9, 0, 0)) },
            Starts(springWeekly));
        var fallWeekly = events.Where(x => x.Title == "WeeklyFall").OrderBy(x => x.Start).ToList();
        Assert.Equal(
            new[] { ExpectedHostUtcMs(tzid, new DateTime(2026, 10, 25, 9, 0, 0)), ExpectedHostUtcMs(tzid, new DateTime(2026, 11, 1, 9, 0, 0)), ExpectedHostUtcMs(tzid, new DateTime(2026, 11, 8, 9, 0, 0)) },
            Starts(fallWeekly));
    }

    [Theory]
    [InlineData("America/Phoenix", "-0700")]
    [InlineData("America/Regina", "-0600")]
    public void North_american_fixed_offset_zones_match_host_rules_year_round(string tzid, string offset)
    {
        var vtz = GoogleFixedVtz(tzid, offset);
        var dates = new[]
        {
            new DateTime(2026, 1, 15, 9, 0, 0),
            new DateTime(2026, 3, 8, 9, 0, 0),
            new DateTime(2026, 7, 15, 9, 0, 0),
            new DateTime(2026, 11, 1, 9, 0, 0),
            new DateTime(2028, 12, 15, 9, 0, 0),
        };

        var components = new List<string> { $"X-WR-TIMEZONE:{tzid}", vtz };
        for (var i = 0; i < dates.Length; i++)
        {
            components.Add(IcsFixtures.Event(
                $"UID:fix-{i}",
                $"SUMMARY:F{i}",
                $"DTSTART;TZID={tzid}:{dates[i]:yyyyMMdd'T'HHmmss}",
                $"DTEND;TZID={tzid}:{dates[i].AddHours(1):yyyyMMdd'T'HHmmss}"));
        }

        var events = Expand(IcsFixtures.Wrap(components.ToArray()), Ms(2026, 1, 1), Ms(2029, 1, 1));
        for (var i = 0; i < dates.Length; i++)
        {
            Assert.Equal(ExpectedHostUtcMs(tzid, dates[i]), Assert.Single(events, x => x.Title == $"F{i}").Start);
        }
    }

    [Theory]
    [InlineData("Europe/London", "+0000", "+0100", "01", "02", 1, 2)]
    [InlineData("Europe/Berlin", "+0100", "+0200", "02", "03", 2, 3)]
    [InlineData("Europe/Paris", "+0100", "+0200", "02", "03", 2, 3)]
    [InlineData("Europe/Helsinki", "+0200", "+0300", "03", "04", 3, 4)]
    public void European_zones_match_host_rules_across_both_transitions(
        string tzid, string stdOffset, string dstOffset, string springHour, string fallHour, int springH, int fallH)
    {
        var vtz = GoogleEuropeVtz(tzid, stdOffset, dstOffset, springHour, fallHour);
        var samples = new[]
        {
            new DateTime(2026, 3, 29, springH - 1, 30, 0),
            new DateTime(2026, 3, 29, springH, 30, 0),
            new DateTime(2026, 3, 29, springH + 1, 30, 0),
            new DateTime(2026, 7, 15, 10, 0, 0),
            new DateTime(2026, 10, 25, fallH - 2, 30, 0),
            new DateTime(2026, 10, 25, fallH - 1, 30, 0),
            new DateTime(2026, 10, 25, fallH, 30, 0),
        };

        var components = new List<string> { $"X-WR-TIMEZONE:{tzid}", vtz };
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            components.Add(IcsFixtures.Event(
                $"UID:eu-{i}",
                $"SUMMARY:E{i}",
                $"DTSTART;TZID={tzid}:{s:yyyyMMdd'T'HHmmss}",
                $"DTEND;TZID={tzid}:{s.AddHours(1):yyyyMMdd'T'HHmmss}"));
        }
        components.Add(IcsFixtures.Event(
            "UID:eu-weekly-spring",
            "SUMMARY:WeeklySpring",
            $"DTSTART;TZID={tzid}:20260322T090000",
            $"DTEND;TZID={tzid}:20260322T100000",
            "RRULE:FREQ=WEEKLY;COUNT=3"));
        components.Add(IcsFixtures.Event(
            "UID:eu-weekly-fall",
            "SUMMARY:WeeklyFall",
            $"DTSTART;TZID={tzid}:20261018T090000",
            $"DTEND;TZID={tzid}:20261018T100000",
            "RRULE:FREQ=WEEKLY;COUNT=3"));

        var events = Expand(IcsFixtures.Wrap(components.ToArray()), Ms(2026, 1, 1), Ms(2027, 1, 1));

        for (var i = 0; i < samples.Length; i++)
        {
            Assert.Equal(ExpectedHostUtcMs(tzid, samples[i]), Assert.Single(events, x => x.Title == $"E{i}").Start);
        }
        var springWeekly = events.Where(x => x.Title == "WeeklySpring").OrderBy(x => x.Start).ToList();
        Assert.Equal(
            new[] { ExpectedHostUtcMs(tzid, new DateTime(2026, 3, 22, 9, 0, 0)), ExpectedHostUtcMs(tzid, new DateTime(2026, 3, 29, 9, 0, 0)), ExpectedHostUtcMs(tzid, new DateTime(2026, 4, 5, 9, 0, 0)) },
            Starts(springWeekly));
        var fallWeekly = events.Where(x => x.Title == "WeeklyFall").OrderBy(x => x.Start).ToList();
        Assert.Equal(
            new[] { ExpectedHostUtcMs(tzid, new DateTime(2026, 10, 18, 9, 0, 0)), ExpectedHostUtcMs(tzid, new DateTime(2026, 10, 25, 9, 0, 0)), ExpectedHostUtcMs(tzid, new DateTime(2026, 11, 1, 9, 0, 0)) },
            Starts(fallWeekly));
    }

    [Fact]
    public void Outlook_feeds_with_1601_vtimezone_match_host_rules_across_transitions()
    {
        var ics = IcsFixtures.Wrap(
            "BEGIN:VTIMEZONE\r\n" +
            "TZID:Pacific Standard Time\r\n" +
            "BEGIN:STANDARD\r\nDTSTART:16010101T020000\r\nTZOFFSETFROM:-0700\r\nTZOFFSETTO:-0800\r\nRRULE:FREQ=YEARLY;INTERVAL=1;BYDAY=1SU;BYMONTH=11\r\nEND:STANDARD\r\n" +
            "BEGIN:DAYLIGHT\r\nDTSTART:16010101T020000\r\nTZOFFSETFROM:-0800\r\nTZOFFSETTO:-0700\r\nRRULE:FREQ=YEARLY;INTERVAL=1;BYDAY=2SU;BYMONTH=3\r\nEND:DAYLIGHT\r\n" +
            "END:VTIMEZONE",
            "BEGIN:VTIMEZONE\r\n" +
            "TZID:W. Europe Standard Time\r\n" +
            "BEGIN:STANDARD\r\nDTSTART:16010101T030000\r\nTZOFFSETFROM:+0200\r\nTZOFFSETTO:+0100\r\nRRULE:FREQ=YEARLY;INTERVAL=1;BYDAY=-1SU;BYMONTH=10\r\nEND:STANDARD\r\n" +
            "BEGIN:DAYLIGHT\r\nDTSTART:16010101T020000\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0200\r\nRRULE:FREQ=YEARLY;INTERVAL=1;BYDAY=-1SU;BYMONTH=3\r\nEND:DAYLIGHT\r\n" +
            "END:VTIMEZONE",
            IcsFixtures.Event("UID:ol-pac", "SUMMARY:Pac", "DTSTART;TZID=Pacific Standard Time:20260301T100000", "DTEND;TZID=Pacific Standard Time:20260301T110000", "RRULE:FREQ=WEEKLY;COUNT=3"),
            IcsFixtures.Event("UID:ol-eu", "SUMMARY:Eu", "DTSTART;TZID=W. Europe Standard Time:20261018T100000", "DTEND;TZID=W. Europe Standard Time:20261018T110000", "RRULE:FREQ=WEEKLY;COUNT=3"));

        var events = Expand(ics, Ms(2026, 1, 1), Ms(2027, 1, 1));

        var pac = events.Where(e => e.Title == "Pac").OrderBy(e => e.Start).ToList();
        Assert.Equal(
            new[]
            {
                ExpectedHostUtcMs("Pacific Standard Time", new DateTime(2026, 3, 1, 10, 0, 0)),
                ExpectedHostUtcMs("Pacific Standard Time", new DateTime(2026, 3, 8, 10, 0, 0)),
                ExpectedHostUtcMs("Pacific Standard Time", new DateTime(2026, 3, 15, 10, 0, 0)),
            },
            Starts(pac));

        var eu = events.Where(e => e.Title == "Eu").OrderBy(e => e.Start).ToList();
        Assert.Equal(
            new[]
            {
                ExpectedHostUtcMs("W. Europe Standard Time", new DateTime(2026, 10, 18, 10, 0, 0)),
                ExpectedHostUtcMs("W. Europe Standard Time", new DateTime(2026, 10, 25, 10, 0, 0)),
                ExpectedHostUtcMs("W. Europe Standard Time", new DateTime(2026, 11, 1, 10, 0, 0)),
            },
            Starts(eu));
    }

    [Fact]
    public void Icloud_style_vtimezone_with_historical_rdates_and_rrule_matches_host_rules()
    {
        var ics = IcsFixtures.Wrap(
            "X-WR-TIMEZONE:America/New_York",
            "BEGIN:VTIMEZONE\r\n" +
            "TZID:America/New_York\r\n" +
            "X-LIC-LOCATION:America/New_York\r\n" +
            "BEGIN:STANDARD\r\nTZOFFSETFROM:-0400\r\nTZOFFSETTO:-0500\r\nTZNAME:EST\r\nDTSTART:19671029T020000\r\nRDATE:19681027T020000,19691026T020000,20061029T020000\r\nEND:STANDARD\r\n" +
            "BEGIN:DAYLIGHT\r\nTZOFFSETFROM:-0500\r\nTZOFFSETTO:-0400\r\nTZNAME:EDT\r\nDTSTART:19870405T020000\r\nRDATE:20050403T020000,20060402T020000\r\nEND:DAYLIGHT\r\n" +
            "BEGIN:DAYLIGHT\r\nTZOFFSETFROM:-0500\r\nTZOFFSETTO:-0400\r\nTZNAME:EDT\r\nDTSTART:20070311T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU\r\nEND:DAYLIGHT\r\n" +
            "BEGIN:STANDARD\r\nTZOFFSETFROM:-0400\r\nTZOFFSETTO:-0500\r\nTZNAME:EST\r\nDTSTART:20071104T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU\r\nEND:STANDARD\r\n" +
            "END:VTIMEZONE",
            IcsFixtures.Event("UID:ic-1", "SUMMARY:Winter", "DTSTART;TZID=America/New_York:20260115T090000", "DTEND;TZID=America/New_York:20260115T100000"),
            IcsFixtures.Event("UID:ic-2", "SUMMARY:Summer", "DTSTART;TZID=America/New_York:20260715T090000", "DTEND;TZID=America/New_York:20260715T100000"),
            IcsFixtures.Event("UID:ic-3", "SUMMARY:FallOverlap", "DTSTART;TZID=America/New_York:20261101T013000", "DTEND;TZID=America/New_York:20261101T023000"));

        var events = Expand(ics, Ms(2026, 1, 1), Ms(2027, 1, 1));

        Assert.Equal(ExpectedHostUtcMs("America/New_York", new DateTime(2026, 1, 15, 9, 0, 0)), Assert.Single(events, e => e.Title == "Winter").Start);
        Assert.Equal(ExpectedHostUtcMs("America/New_York", new DateTime(2026, 7, 15, 9, 0, 0)), Assert.Single(events, e => e.Title == "Summer").Start);
        Assert.Equal(ExpectedHostUtcMs("America/New_York", new DateTime(2026, 11, 1, 1, 30, 0)), Assert.Single(events, e => e.Title == "FallOverlap").Start);
    }

    [Fact]
    public void Feeds_without_vtimezone_resolve_tzid_default_zone_and_floating_times()
    {
        var tzidOnly = IcsFixtures.Wrap(
            IcsFixtures.Event("UID:t1", "SUMMARY:Ny", "DTSTART;TZID=America/New_York:20260701T100000", "DTEND;TZID=America/New_York:20260701T110000"),
            IcsFixtures.Event("UID:t2", "SUMMARY:Win", "DTSTART;TZID=W. Europe Standard Time:20260701T100000", "DTEND;TZID=W. Europe Standard Time:20260701T110000"));
        var tzidEvents = Expand(tzidOnly, Ms(2026, 6, 30), Ms(2026, 7, 2));
        Assert.Equal(Ms(2026, 7, 1, 14), Assert.Single(tzidEvents, e => e.Title == "Ny").Start);
        Assert.Equal(Ms(2026, 7, 1, 8), Assert.Single(tzidEvents, e => e.Title == "Win").Start);

        var defaultOnly = IcsFixtures.Wrap(
            "X-WR-TIMEZONE:Europe/Paris",
            IcsFixtures.Event("UID:d1", "SUMMARY:Paris", "DTSTART:20260701T100000", "DTEND:20260701T110000"));
        var defaultEvents = Expand(defaultOnly, Ms(2026, 6, 30), Ms(2026, 7, 2));
        Assert.Equal(Ms(2026, 7, 1, 8), Assert.Single(defaultEvents).Start);

        var floatingFeed = IcsParser.Parse(IcsFixtures.Wrap(
            IcsFixtures.Event("UID:f1", "SUMMARY:Float", "DTSTART:20260701T100000", "DTEND:20260701T110000")));
        var fixedLocal = TimeZoneInfo.CreateCustomTimeZone("Test Local", TimeSpan.FromHours(5), "Test", "Test");
        var floatingEvents = new List<Nexus.Service.Models.Calendar.CalendarEventDto>();
        IcsEventExpander.Expand(floatingFeed, "cal-float", Ms(2026, 6, 30), Ms(2026, 7, 2), floatingEvents, new IcsZoneResolver(floatingFeed, localZone: fixedLocal));
        Assert.Equal(Ms(2026, 7, 1, 5), Assert.Single(floatingEvents).Start);
    }

    [Fact]
    public void Fall_back_overlap_utc_rdate_and_until_match_host_path_for_berlin_and_los_angeles()
    {
        var berlinVtz = GoogleEuropeVtz("Europe/Berlin", "+0100", "+0200", "02", "03");
        var laVtz = GoogleNorthAmericaVtz("America/Los_Angeles", "-0800", "-0700");

        void AssertOverlapParity(string tzid, string vtz, string masterStart, string masterEnd, string firstPassUtc, string secondPassUtc, long fromMs, long toMs)
        {
            var rdateFirst = IcsFixtures.Event("UID:rd1", "SUMMARY:First", $"DTSTART;TZID={tzid}:{masterStart}", $"DTEND;TZID={tzid}:{masterEnd}", $"RDATE:{firstPassUtc}");
            var rdateSecond = IcsFixtures.Event("UID:rd2", "SUMMARY:Second", $"DTSTART;TZID={tzid}:{masterStart}", $"DTEND;TZID={tzid}:{masterEnd}", $"RDATE:{secondPassUtc}");
            var untilFirst = IcsFixtures.Event("UID:u1", "SUMMARY:UntilFirst", $"DTSTART;TZID={tzid}:{masterStart}", $"DTEND;TZID={tzid}:{masterEnd}", $"RRULE:FREQ=DAILY;UNTIL={firstPassUtc}");
            var untilSecond = IcsFixtures.Event("UID:u2", "SUMMARY:UntilSecond", $"DTSTART;TZID={tzid}:{masterStart}", $"DTEND;TZID={tzid}:{masterEnd}", $"RRULE:FREQ=DAILY;UNTIL={secondPassUtc}");

            var withVtz = Expand(IcsFixtures.Wrap(vtz, rdateFirst, rdateSecond, untilFirst, untilSecond), fromMs, toMs);
            var hostOnly = Expand(IcsFixtures.Wrap(rdateFirst, rdateSecond, untilFirst, untilSecond), fromMs, toMs);

            Assert.Equal(
                hostOnly.OrderBy(e => e.Title).ThenBy(e => e.Start).Select(e => (e.Title, e.Start)),
                withVtz.OrderBy(e => e.Title).ThenBy(e => e.Start).Select(e => (e.Title, e.Start)));

            // Second-pass UTC RDATE must land at its exact UTC instant (not shifted an hour late).
            var secondPassMs = new DateTimeOffset(DateTime.ParseExact(secondPassUtc, "yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal)).ToUnixTimeMilliseconds();
            Assert.Contains(withVtz, e => e.Title == "Second" && e.Start == secondPassMs);
        }

        AssertOverlapParity("Europe/Berlin", berlinVtz, "20261024T023000", "20261024T030000", "20261025T003000Z", "20261025T013000Z", Ms(2026, 10, 23), Ms(2026, 10, 27));
        AssertOverlapParity("America/Los_Angeles", laVtz, "20261031T013000", "20261031T020000", "20261101T083000Z", "20261101T093000Z", Ms(2026, 10, 30), Ms(2026, 11, 3));
    }

    [Fact]
    public void Southern_hemisphere_spring_forward_and_fall_back_utc_rdate_and_until_match_host_path()
    {
        static string SouthernVtz(string tzid, string stdOffset, string dstOffset, string springMonth, string springByDay) =>
            "BEGIN:VTIMEZONE\r\n" +
            $"TZID:{tzid}\r\n" +
            $"X-LIC-LOCATION:{tzid}\r\n" +
            $"BEGIN:STANDARD\r\nTZOFFSETFROM:{dstOffset}\r\nTZOFFSETTO:{stdOffset}\r\nDTSTART:19700405T030000\r\nRRULE:FREQ=YEARLY;BYMONTH=4;BYDAY=1SU\r\nEND:STANDARD\r\n" +
            $"BEGIN:DAYLIGHT\r\nTZOFFSETFROM:{stdOffset}\r\nTZOFFSETTO:{dstOffset}\r\nDTSTART:19701004T020000\r\nRRULE:FREQ=YEARLY;BYMONTH={springMonth};BYDAY={springByDay}\r\nEND:DAYLIGHT\r\n" +
            "END:VTIMEZONE";

        var sydneyVtz = SouthernVtz("Australia/Sydney", "+1000", "+1100", "10", "1SU");
        var aucklandVtz = SouthernVtz("Pacific/Auckland", "+1200", "+1300", "9", "-1SU");

        void AssertSouthernParity(
            string tzid,
            string vtz,
            string springMasterStart,
            string springMasterEnd,
            string beforeGapUtc,
            string afterGapUtc,
            long springFrom,
            long springTo,
            string fallMasterStart,
            string fallMasterEnd,
            string firstPassUtc,
            string secondPassUtc,
            long fallFrom,
            long fallTo)
        {
            var springUntil = IcsFixtures.Event("UID:su", "SUMMARY:SpringUntil", $"DTSTART;TZID={tzid}:{springMasterStart}", $"DTEND;TZID={tzid}:{springMasterEnd}", $"RRULE:FREQ=DAILY;UNTIL={afterGapUtc}");
            var springRdateBefore = IcsFixtures.Event("UID:srb", "SUMMARY:SpringBefore", $"DTSTART;TZID={tzid}:{springMasterStart}", $"DTEND;TZID={tzid}:{springMasterEnd}", $"RDATE:{beforeGapUtc}");
            var springRdateAfter = IcsFixtures.Event("UID:sra", "SUMMARY:SpringAfter", $"DTSTART;TZID={tzid}:{springMasterStart}", $"DTEND;TZID={tzid}:{springMasterEnd}", $"RDATE:{afterGapUtc}");

            var springWithVtz = Expand(IcsFixtures.Wrap(vtz, springUntil, springRdateBefore, springRdateAfter), springFrom, springTo);
            var springHostOnly = Expand(IcsFixtures.Wrap(springUntil, springRdateBefore, springRdateAfter), springFrom, springTo);
            Assert.Equal(
                springHostOnly.OrderBy(e => e.Title).ThenBy(e => e.Start).Select(e => (e.Title, e.Start)),
                springWithVtz.OrderBy(e => e.Title).ThenBy(e => e.Start).Select(e => (e.Title, e.Start)));
            Assert.Equal(4, springWithVtz.Count(e => e.Title == "SpringUntil"));

            var fallRdateFirst = IcsFixtures.Event("UID:fr1", "SUMMARY:FallFirst", $"DTSTART;TZID={tzid}:{fallMasterStart}", $"DTEND;TZID={tzid}:{fallMasterEnd}", $"RDATE:{firstPassUtc}");
            var fallRdateSecond = IcsFixtures.Event("UID:fr2", "SUMMARY:FallSecond", $"DTSTART;TZID={tzid}:{fallMasterStart}", $"DTEND;TZID={tzid}:{fallMasterEnd}", $"RDATE:{secondPassUtc}");
            var fallUntilFirst = IcsFixtures.Event("UID:fu1", "SUMMARY:FallUntilFirst", $"DTSTART;TZID={tzid}:{fallMasterStart}", $"DTEND;TZID={tzid}:{fallMasterEnd}", $"RRULE:FREQ=DAILY;UNTIL={firstPassUtc}");
            var fallUntilSecond = IcsFixtures.Event("UID:fu2", "SUMMARY:FallUntilSecond", $"DTSTART;TZID={tzid}:{fallMasterStart}", $"DTEND;TZID={tzid}:{fallMasterEnd}", $"RRULE:FREQ=DAILY;UNTIL={secondPassUtc}");

            var fallWithVtz = Expand(IcsFixtures.Wrap(vtz, fallRdateFirst, fallRdateSecond, fallUntilFirst, fallUntilSecond), fallFrom, fallTo);
            var fallHostOnly = Expand(IcsFixtures.Wrap(fallRdateFirst, fallRdateSecond, fallUntilFirst, fallUntilSecond), fallFrom, fallTo);
            Assert.Equal(
                fallHostOnly.OrderBy(e => e.Title).ThenBy(e => e.Start).Select(e => (e.Title, e.Start)),
                fallWithVtz.OrderBy(e => e.Title).ThenBy(e => e.Start).Select(e => (e.Title, e.Start)));
        }

        AssertSouthernParity(
            "Australia/Sydney",
            sydneyVtz,
            "20261001T033000", "20261001T040000", "20261003T153000Z", "20261003T163000Z", Ms(2026, 9, 30), Ms(2026, 10, 6),
            "20260404T023000", "20260404T030000", "20260404T153000Z", "20260404T163000Z", Ms(2026, 4, 3), Ms(2026, 4, 7));

        AssertSouthernParity(
            "Pacific/Auckland",
            aucklandVtz,
            "20260924T033000", "20260924T040000", "20260926T133000Z", "20260926T143000Z", Ms(2026, 9, 23), Ms(2026, 9, 29),
            "20260404T023000", "20260404T030000", "20260404T133000Z", "20260404T143000Z", Ms(2026, 4, 3), Ms(2026, 4, 7));
    }

    [Theory]
    [InlineData("BEGIN:VTIMEZONE\r\nTZID:America/New_York\r\nEND:VTIMEZONE")]
    [InlineData("BEGIN:VTIMEZONE\r\nTZID:America/New_York\r\nBEGIN:STANDARD\r\nDTSTART:20200101T020000\r\nEND:STANDARD\r\nEND:VTIMEZONE")]
    [InlineData("BEGIN:VTIMEZONE\r\nTZID:America/New_York\r\nBEGIN:STANDARD\r\nTZOFFSETFROM:bad\r\nTZOFFSETTO:-0500\r\nDTSTART:20200101T020000\r\nEND:STANDARD\r\nEND:VTIMEZONE")]
    [InlineData("BEGIN:VTIMEZONE\r\nTZID:America/New_York\r\nBEGIN:STANDARD\r\nTZOFFSETFROM:-0400\r\nTZOFFSETTO:-0500\r\nDTSTART:20200101T020000\r\nRRULE:FREQ=HOURLY;INTERVAL=1\r\nEND:STANDARD\r\nEND:VTIMEZONE")]
    public void Malformed_vtimezones_fall_through_to_host_zone_like_main(string badVtz)
    {
        var ics = IcsFixtures.Wrap(
            badVtz,
            IcsFixtures.Event("UID:m1", "SUMMARY:M", "DTSTART;TZID=America/New_York:20260701T100000", "DTEND;TZID=America/New_York:20260701T110000"));

        var events = Expand(ics, Ms(2026, 6, 30), Ms(2026, 7, 2));

        Assert.Equal(ExpectedHostUtcMs("America/New_York", new DateTime(2026, 7, 1, 10, 0, 0)), Assert.Single(events).Start);
    }

    [Theory]
    [InlineData("America/New_York")]
    [InlineData("America/Los_Angeles")]
    [InlineData("Europe/Berlin")]
    [InlineData("Pacific Standard Time")]
    public void All_day_events_single_multiday_and_recurring_preserve_dates_across_zones(string defaultTz)
    {
        var ics = IcsFixtures.Wrap(
            $"X-WR-TIMEZONE:{defaultTz}",
            IcsFixtures.Event("UID:ad-1", "SUMMARY:Single", "DTSTART;VALUE=DATE:20260308", "DTEND;VALUE=DATE:20260309"),
            IcsFixtures.Event("UID:ad-2", "SUMMARY:Multi", "DTSTART;VALUE=DATE:20261031", "DTEND;VALUE=DATE:20261103"),
            IcsFixtures.Event("UID:ad-3", "SUMMARY:Weekly", "DTSTART;VALUE=DATE:20260301", "DTEND;VALUE=DATE:20260302", "RRULE:FREQ=WEEKLY;COUNT=3"));

        var events = Expand(ics, Ms(2026, 1, 1), Ms(2027, 1, 1));

        var single = Assert.Single(events, e => e.Title == "Single");
        Assert.True(single.AllDay);
        Assert.Equal("2026-03-08", single.StartDate);
        Assert.Equal("2026-03-09", single.EndDate);

        var multi = Assert.Single(events, e => e.Title == "Multi");
        Assert.True(multi.AllDay);
        Assert.Equal("2026-10-31", multi.StartDate);
        Assert.Equal("2026-11-03", multi.EndDate);

        var weekly = events.Where(e => e.Title == "Weekly").OrderBy(e => e.StartDate).ToList();
        Assert.All(weekly, e => Assert.True(e.AllDay));
        Assert.Equal(new[] { "2026-03-01", "2026-03-08", "2026-03-15" }, weekly.Select(e => e.StartDate));
        Assert.Equal(new[] { "2026-03-02", "2026-03-09", "2026-03-16" }, weekly.Select(e => e.EndDate));
    }
}
