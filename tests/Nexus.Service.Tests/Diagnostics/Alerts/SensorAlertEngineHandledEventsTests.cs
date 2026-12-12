using Nexus.Service.Tests.Monitoring.Events;
using Xunit;

namespace Nexus.Service.Tests.Diagnostics.Alerts;

public partial class SensorAlertEngineTests
{
    [Fact]
    public void A_raised_alert_records_the_sensor_name_once()
    {
        using var capture = new HandledEventsCapture();
        var rig = new Rig();
        var rule = TempRule(raise: 0);
        rule.Sensor.Name = "Handled Test Sensor";
        rig.AddRule(rule);
        rig.SetTemp(90, name: "Handled Test Sensor");

        rig.Seconds(1);
        rig.Seconds(5);

        Assert.Single(capture.Of("auto.alert"), e => e.Detail == "Handled Test Sensor");
    }
}
