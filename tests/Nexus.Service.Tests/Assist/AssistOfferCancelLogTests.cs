using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace Nexus.Service.Tests.Assist;

[CollectionDefinition("AssistConsoleError", DisableParallelization = true)]
public sealed class AssistConsoleErrorCollection;

/// <summary>Swaps Console.Error, so it runs alone.</summary>
[Collection("AssistConsoleError")]
public sealed class AssistOfferCancelLogTests
{
    [Fact]
    public async Task A_failed_offer_cancel_logs_the_error_type_and_status_but_no_session_id()
    {
        var realError = Console.Error;
        var log = new StringWriter();
        try
        {
            Console.SetError(log);
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();
            env.Relay.FailNextHostConnects = 1;
            env.Api.FailCancelOfferWithStatus = 503;
            Assert.False((await env.Coordinator.StartOfferAsync("com.ibuypower.control")).Succeeded);

            var text = log.ToString();
            Assert.Contains("[assist] offer cancel failed: AssistApiException HTTP 503", text);
            Assert.DoesNotContain(env.Api.LastCreatedOfferSessionId!, text);
        }
        finally
        {
            Console.SetError(realError);
        }
    }
}
