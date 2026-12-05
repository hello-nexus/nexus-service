using System;
using System.IO;
using System.Linq;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

/// <summary>The standing grant for key presses and typed text: when it ends, and what clears it.</summary>
public sealed class WingmanWidgetApprovalsInputTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-approvals-input-" + Guid.NewGuid().ToString("n"));
    private readonly JsonConfigStore _store;
    private readonly WingmanWidgetApprovals _approvals;

    public WingmanWidgetApprovalsInputTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
        _approvals = new WingmanWidgetApprovals(_store);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static AppEntry Local(string id, params string[] dispatch) => new()
    {
        Id = id,
        RootPath = "/apps/" + id,
        Source = AppInstallPaths.Source.Local,
        Manifest = new AppManifest { Id = id, Version = "1.0.0", Capabilities = new AppManifestCapabilities { Dispatch = dispatch.ToList() } },
    };

    [Fact]
    public void Reconcile_keeps_the_grant_of_a_loaded_local_app_that_still_lists_a_key_action()
    {
        var app = Local("local.keys", "system.sendKeys");
        Assert.True(_approvals.GrantInput(app));

        _approvals.ReconcileInput(new[] { app });

        Assert.True(_approvals.InputGranted(app));
    }

    [Fact]
    public void Reconcile_ends_the_grant_of_an_app_that_is_gone()
    {
        var app = Local("local.keys", "system.sendKeys");
        _approvals.GrantInput(app);

        _approvals.ReconcileInput(Array.Empty<AppEntry>());

        Assert.False(_approvals.InputGranted(app));
        Assert.False(_store.Load().WingmanWidgetApprovals.ContainsKey(app.Id));
    }

    [Fact]
    public void Reconcile_ends_the_grant_when_the_manifest_drops_the_key_actions_and_it_stays_ended_when_they_return()
    {
        var app = Local("local.keys", "system.sendKeys");
        _approvals.GrantInput(app);

        _approvals.ReconcileInput(new[] { Local("local.keys", "system.power") });
        _approvals.ReconcileInput(new[] { app });

        Assert.False(_approvals.InputGranted(app));
    }

    [Fact]
    public void Reconcile_ends_the_grant_when_the_origin_is_no_longer_local()
    {
        var app = Local("local.keys", "system.sendKeys");
        _approvals.GrantInput(app);
        var market = new AppEntry { Id = app.Id, RootPath = app.RootPath, Source = AppInstallPaths.Source.User, Manifest = app.Manifest };

        _approvals.ReconcileInput(new[] { market });

        Assert.False(_approvals.InputGranted(app));
    }

    [Fact]
    public void Reconcile_leaves_host_approvals_alone_when_it_ends_a_grant()
    {
        var app = Local("local.keys", "system.sendKeys");
        app.Manifest.Capabilities.NetFetch = new() { "example.com" };
        _approvals.Approve(app, null, all: true);
        _approvals.GrantInput(app);

        _approvals.ReconcileInput(Array.Empty<AppEntry>());

        Assert.False(_store.Load().WingmanWidgetApprovals[app.Id].StandingInput);
        Assert.Contains("example.com", _store.Load().WingmanWidgetApprovals[app.Id].Hosts);
    }

    [Fact]
    public void Revoking_every_approval_also_ends_the_grant_but_revoking_named_hosts_does_not()
    {
        var app = Local("local.keys", "system.sendKeys");
        app.Manifest.Capabilities.NetFetch = new() { "a.example.com", "b.example.com" };
        _approvals.Approve(app, null, all: true);
        _approvals.GrantInput(app);

        _approvals.Revoke(app, new[] { "a.example.com" }, all: false);
        Assert.True(_approvals.InputGranted(app));

        _approvals.Revoke(app, null, all: true);
        Assert.False(_approvals.InputGranted(app));
    }
}
