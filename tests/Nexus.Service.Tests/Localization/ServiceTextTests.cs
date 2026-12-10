using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Nexus.Service.Diagnostics;
using Nexus.Service.Diagnostics.Alerts;
using Nexus.Service.Localization;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Localization;

[CollectionDefinition("ServiceTextGlobal", DisableParallelization = true)]
public class ServiceTextGlobalCollection;

// These tests swap the process-wide language source, so no other test class may run beside them.
[Collection("ServiceTextGlobal")]
public class ServiceTextTests
{
    private static IDisposable Lang(string language)
    {
        ServiceText.UseLanguageSource(() => language);
        return new Reset();
    }

    private sealed class Reset : IDisposable
    {
        public void Dispose() => ServiceText.UseLanguageSource(null);
    }

    // The locale files nexus-web ships (src/locales/*.json); the service table must cover the same set.
    private static readonly string[] WebLocales =
    {
        "cs", "de", "en", "es", "fr", "fur", "it", "ja", "ko", "nl", "pl", "pt-BR", "pt", "ru", "tr", "zh-CN", "zh-TW",
    };

    // Words that are the same in English and the locale (a shared loanword or a proper noun).
    private static readonly HashSet<(string Locale, string Key)> SameAsEnglish = new()
    {
        ("fr", "tray.batteries"),
    };

    private static readonly Regex Placeholder = new(@"\{[0-9a-z]+\}", RegexOptions.Compiled);

    [Fact]
    public void Table_covers_exactly_the_web_locales()
    {
        Assert.Equal(WebLocales.OrderBy(x => x, StringComparer.Ordinal), ServiceText.Languages.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void Every_locale_has_every_key_and_nothing_extra()
    {
        var english = ServiceText.Keys.ToHashSet();
        Assert.NotEmpty(english);
        foreach (var locale in WebLocales)
        {
            foreach (var key in english)
            {
                var text = ServiceText.For(locale, key);
                Assert.False(string.IsNullOrWhiteSpace(text), $"{locale} {key} is empty");
                Assert.NotEqual(key, text);
            }
        }
    }

    [Fact]
    public void Translations_keep_the_placeholders_and_are_not_English_copies()
    {
        foreach (var key in ServiceText.Keys)
        {
            var english = ServiceText.For("en", key);
            var expected = Placeholder.Matches(english).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();
            foreach (var locale in WebLocales.Where(l => l != "en"))
            {
                var text = ServiceText.For(locale, key);
                var found = Placeholder.Matches(text).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();
                Assert.True(expected.SequenceEqual(found), $"{locale} {key}: placeholders {string.Join(",", found)} differ from {string.Join(",", expected)}");
                // Key-cap names ("key.*") print the same as English on many keyboards.
                if (!SameAsEnglish.Contains((locale, key)) && !key.StartsWith("key.", StringComparison.Ordinal))
                {
                    Assert.NotEqual(english, text);
                }
            }
        }
    }

    [Fact]
    public void No_dashes_in_any_string()
    {
        foreach (var locale in WebLocales)
        {
            foreach (var key in ServiceText.Keys)
            {
                var text = ServiceText.For(locale, key);
                Assert.DoesNotContain('\u2014', text);
                Assert.DoesNotContain('\u2013', text);
            }
        }
    }

    [Theory]
    [InlineData("pt-BR", "Configurações")]
    [InlineData("pt-br", "Configurações")]
    [InlineData("pt_BR", "Configurações")]
    [InlineData("pt-PT", "Definições")]
    [InlineData("de-AT", "Einstellungen")]
    [InlineData("zh-HK", "Settings")]
    [InlineData("xx", "Settings")]
    [InlineData("", "Settings")]
    [InlineData(null, "Settings")]
    public void Unknown_or_regional_language_resolves_to_the_nearest_table_or_English(string? language, string expected)
    {
        Assert.Equal(expected, ServiceText.For(language, "tray.settings"));
    }

    [Fact]
    public void Missing_key_returns_the_key()
    {
        Assert.Equal("no.such.key", ServiceText.For("de", "no.such.key"));
    }

    [Fact]
    public void Placeholders_are_filled_in_the_chosen_language()
    {
        Assert.Equal("Nexus 3.1 is ready", ServiceText.For("en", "balloon.updateTitle", "3.1"));
        Assert.Equal("O Nexus 3.1 está pronto".Replace("O Nexus", "Nexus"), ServiceText.For("pt-BR", "balloon.updateTitle", "3.1"));
    }

    [Fact]
    public void Language_is_read_on_every_call_so_a_change_applies_at_once()
    {
        var saved = "en";
        ServiceText.UseLanguageSource(() => saved);
        try
        {
            Assert.Equal("Shut down", ServiceText.Get("tray.shutDown"));
            saved = "pt-BR";
            Assert.Equal("Desligar", ServiceText.Get("tray.shutDown"));
            saved = "klingon";
            Assert.Equal("Shut down", ServiceText.Get("tray.shutDown"));
        }
        finally
        {
            ServiceText.UseLanguageSource(null);
        }
    }

    [Fact]
    public void A_failing_language_source_reads_as_English()
    {
        ServiceText.UseLanguageSource(() => throw new InvalidOperationException("store down"));
        try
        {
            Assert.Equal("Settings", ServiceText.Get("tray.settings"));
        }
        finally
        {
            ServiceText.UseLanguageSource(null);
        }
    }

    [Fact]
    public void Clip_cuts_to_the_limit_with_an_ellipsis_and_leaves_short_text_alone()
    {
        Assert.Equal("Hell\u2026", ServiceText.Clip("Hello world", 5));
        Assert.Equal("Hello", ServiceText.Clip("Hello", 5));
        Assert.Equal("", ServiceText.Clip(null, 5));
    }

    [Fact]
    public void Clip_never_splits_a_surrogate_pair()
    {
        var text = "ab\U0001F600cd";
        var clipped = ServiceText.Clip(text, 4);
        Assert.True(clipped.Length <= 4);
        Assert.False(char.IsHighSurrogate(clipped[^2]));
    }

    [Fact]
    public void Longest_balloon_strings_stay_inside_the_win32_buffers()
    {
        // szInfoTitle holds 63 characters and szInfo 255 and these fixed titles carry no app name.
        foreach (var locale in WebLocales)
        {
            foreach (var key in new[] { "balloon.pairTitle", "transfer.title", "conflict.closedTitle", "driver.title", "reinstall.title", "astral.title" })
            {
                Assert.True(ServiceText.For(locale, key).Length <= 63, $"{locale} {key} is too long for a balloon title");
            }
            foreach (var key in new[] { "ai.onText", "ai.remoteText", "driver.text", "reinstall.text", "balloon.clickFolder" })
            {
                Assert.True(ServiceText.For(locale, key).Length <= 200, $"{locale} {key} is too long for a balloon body");
            }
        }
    }

    [Fact]
    public void Thermal_guard_notice_uses_the_users_unit_in_whole_degrees()
    {
        var cpu = new HealthComponent { Id = "cooling:thermal-guard", Kind = "cooling", Name = "CPU thermal guard", Status = HealthStatuses.Act };
        var trip = new HealthComponentReason("cooling.thermalGuardTrip", HealthStatuses.Act, "Thermal guard tripped, peak 95 C", "d",
            new Dictionary<string, string> { ["peakC"] = "95.3" });
        using (Lang("en"))
        {
            Assert.Equal("Thermal guard tripped, peak 95 \u00b0C", DiagnosticsAlertService.NoticeText(cpu, trip, fahrenheit: false));
            Assert.Equal("Thermal guard tripped, peak 204 \u00b0F", DiagnosticsAlertService.NoticeText(cpu, trip, fahrenheit: true));
        }
        using (Lang("pt-BR"))
        {
            Assert.Equal("Prote\u00e7\u00e3o t\u00e9rmica da CPU", DiagnosticsAlertService.NoticeTitle(cpu));
        }
    }

    [Fact]
    public void Push_title_takes_the_pc_name_as_an_indexed_argument()
    {
        Assert.Equal("Sensor alert on DESKTOP-1", ServiceText.For("en", "alert.pushTitle", "DESKTOP-1"));
        Assert.Equal("Alerta de sensor em DESKTOP-1", ServiceText.For("pt-BR", "alert.pushTitle", "DESKTOP-1"));
        Assert.DoesNotContain("{pc}", ServiceText.For("fur", "alert.pushTitle", "X"));
    }

    [Fact]
    public void Updater_splash_lines_fit_the_window()
    {
        // The splash is 330 px wide and draws each line on one row.
        foreach (var locale in WebLocales)
        {
            Assert.True(ServiceText.For(locale, "splash.title").Length <= 30, $"{locale} splash.title");
            Assert.True(ServiceText.For(locale, "splash.note").Length <= 50, $"{locale} splash.note");
        }
    }

    [Fact]
    public void Smart_findings_in_notices_follow_the_language()
    {
        var drive = new HealthComponent { Id = "d1", Kind = "storage", Name = "Samsung 980", Status = HealthStatuses.Watch };
        HealthComponentReason R(string code, string severity, Dictionary<string, string>? p = null) => new(code, severity, "English summary", "d", p);
        using (Lang("pt-BR"))
        {
            Assert.Equal("Setores realocados: 12", DiagnosticsAlertService.NoticeText(drive, R("smart.reallocated", HealthStatuses.Watch, new() { ["count"] = "12" })));
            Assert.Equal("Setores pendentes: 3", DiagnosticsAlertService.NoticeText(drive, R("smart.pendingSectors", HealthStatuses.Act, new() { ["count"] = "3" })));
            Assert.Equal("O firmware da unidade prev\u00ea uma falha iminente", DiagnosticsAlertService.NoticeText(drive, R("smart.vendorHealth", HealthStatuses.Act, new() { ["kind"] = "predicts" })));
            Assert.Equal("Temperature est\u00e1 no limite do fabricante ou abaixo dele", DiagnosticsAlertService.NoticeText(drive, R("smart.vendorHealth", HealthStatuses.Act, new() { ["kind"] = "attribute", ["name"] = "Temperature" })));
            Assert.Equal("A unidade atingiu sua durabilidade nominal", DiagnosticsAlertService.NoticeText(drive, R("nvme.wearHigh", HealthStatuses.Act)));
            Assert.Equal("A unidade est\u00e1 se aproximando de sua durabilidade nominal", DiagnosticsAlertService.NoticeText(drive, R("nvme.wearHigh", HealthStatuses.Watch)));
            Assert.Equal("Erros de m\u00eddia relatados: 4", DiagnosticsAlertService.NoticeText(drive, R("nvme.mediaErrors", HealthStatuses.Watch, new() { ["count"] = "4" })));
            Assert.Equal("Samsung 980 n\u00e3o est\u00e1 respondendo", DiagnosticsAlertService.NoticeText(drive, R("storage.notResponding", HealthStatuses.Watch, new() { ["name"] = "Samsung 980" })));
            Assert.Equal("Esta unidade n\u00e3o est\u00e1 respondendo", DiagnosticsAlertService.NoticeText(drive, R("storage.notResponding", HealthStatuses.Watch)));
            Assert.Equal("English summary", DiagnosticsAlertService.NoticeText(drive, R("smart.reallocated", HealthStatuses.Watch)));
        }
        using (Lang("en"))
        {
            Assert.Equal("Reallocated sectors: 12", DiagnosticsAlertService.NoticeText(drive, R("smart.reallocated", HealthStatuses.Watch, new() { ["count"] = "12" })));
        }
    }

    [Fact]
    public void Classifier_findings_carry_the_params_the_notice_needs()
    {
        var input = new Nexus.Service.Diagnostics.Storage.SmartClassifierInput(
            Nexus.Service.Diagnostics.Storage.StorageBusKind.Sata,
            new[] { new Nexus.Service.Diagnostics.Storage.SmartAttributeSample(5, "Reallocated", 100, 100, 10, 7) },
            null, null, true);
        var result = Nexus.Service.Diagnostics.Storage.SmartClassifier.Classify(input);
        Assert.Contains(result.Reasons, r => r.Code == "smart.reallocated" && r.Params?["count"] == "7");
        Assert.Contains(result.Reasons, r => r.Code == "smart.vendorHealth" && r.Params?["kind"] == "predicts");
    }

    [Fact]
    public void Alert_sentence_is_formatted_in_english_and_portuguese()
    {
        var rule = new SensorAlertRule { Low = 20, RaiseAfterSeconds = 5, Sensor = new SensorRef { Name = "Battery", Type = "Level" } };
        using (Lang("en"))
        {
            Assert.Equal("Battery Level below 20% for 5 s (now 10%)", SensorAlertText.Describe(rule, "below", 10, "%", fahrenheit: false));
        }
        using (Lang("pt-BR"))
        {
            Assert.Equal("Battery Level abaixo de 20% por 5 s (agora 10%)", SensorAlertText.Describe(rule, "below", 10, "%", fahrenheit: false));
        }
    }

    [Fact]
    public void Alert_above_and_ended_sentences_follow_the_language()
    {
        var rule = new SensorAlertRule { High = 90, RaiseAfterSeconds = 0, Sensor = new SensorRef { Name = "CPU Package", Type = "Temperature" } };
        var ended = new EndedAlert(DateTimeOffset.UnixEpoch, 95, 90, "above");
        using (Lang("en"))
        {
            Assert.Equal("CPU Package Temperature above 90 °C (now 95 °C)", SensorAlertText.Describe(rule, "above", 95, "°C", fahrenheit: false));
            Assert.Equal("CPU Package Temperature was above 90 °C (peak 95 °C), back to normal", SensorAlertText.DescribeEnded(rule, ended, fahrenheit: false, "", "°C"));
        }
        using (Lang("pt-BR"))
        {
            Assert.Equal("CPU Package Temperature acima de 90 °C (agora 95 °C)", SensorAlertText.Describe(rule, "above", 95, "°C", fahrenheit: false));
            Assert.Equal("CPU Package Temperature esteve acima de 90 °C (pico de 95 °C), de volta ao normal", SensorAlertText.DescribeEnded(rule, ended, fahrenheit: false, "", "°C"));
        }
        using (Lang("de"))
        {
            Assert.Equal("CPU Package Temperature über 90 °C (jetzt 95 °C)", SensorAlertText.Describe(rule, "above", 95, "°C", fahrenheit: false));
        }
    }

    [Fact]
    public void Diagnostics_notice_text_follows_the_language_and_keeps_unknown_codes_in_english()
    {
        var component = new HealthComponent { Id = "gpu", Kind = "gpu", Name = "GPU", Status = HealthStatuses.Watch };
        var throttle = new HealthComponentReason("gpu.thermalThrottle", HealthStatuses.Watch, "GPU is hardware throttling", "d");
        var smart = new HealthComponentReason("storage.someSmartFinding", HealthStatuses.Watch, "Reallocated sectors rising", "d");
        using (Lang("pt-BR"))
        {
            Assert.Equal("A GPU está sofrendo limitação por hardware", DiagnosticsAlertService.NoticeText(component, throttle));
            Assert.Equal("Reallocated sectors rising", DiagnosticsAlertService.NoticeText(component, smart));
            Assert.Equal("Requer atenção.", DiagnosticsAlertService.NoticeText(component, null));
        }
        using (Lang("en"))
        {
            Assert.Equal("GPU is hardware throttling", DiagnosticsAlertService.NoticeText(component, throttle));
        }
    }

    [Fact]
    public void Diagnostics_notice_fills_counts_and_names_from_the_reason()
    {
        var system = new HealthComponent { Id = "system", Kind = "system", Name = "System", Status = HealthStatuses.Watch };
        var pnp = new HealthComponentReason("system.pnpProblems", HealthStatuses.Watch, "2 device(s) reporting a Device Manager problem", "d",
            new Dictionary<string, string> { ["count"] = "2" });
        var fan = new HealthComponent { Id = "cooling:f1", Kind = "cooling", Name = "Fan 1", Status = HealthStatuses.Act };
        var stall = new HealthComponentReason("cooling.fanStall", HealthStatuses.Act, "Fan 1 reports 0 RPM while driven", "d");
        using (Lang("pt-BR"))
        {
            Assert.Equal("2 dispositivo(s) com problema no Gerenciador de Dispositivos", DiagnosticsAlertService.NoticeText(system, pnp));
            Assert.Equal("Fan 1 informa 0 RPM mesmo sendo acionado", DiagnosticsAlertService.NoticeText(fan, stall));
        }
    }
}
