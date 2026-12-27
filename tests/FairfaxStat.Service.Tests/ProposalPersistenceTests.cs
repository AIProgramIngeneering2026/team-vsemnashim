using System.Text.Json;
using System.Text.Json.Nodes;

namespace FairfaxStat.Service.Tests;

public sealed class ProposalPersistenceTests
{
    [Fact]
    public async Task AFullLengthUnicodeDecisionSurvivesRestartAlongsideTheOriginalReport()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sqlite");
        try
        {
            string job;
            Reply status, report, saved;
            // The last scalar uses two UTF-16 code units and still fits in 500 characters.
            string comment = new string('я', 499) + "📋";
            await using (var service = await ServiceFixture.Start(path, new()))
            {
                job = (await service.Create(Guid.NewGuid())).Location!;
                status = await service.WaitTerminal(job);
                report = await service.Send("GET", job + "/result");
                Assert.Equal(200, report.Status);
                var proposal = await service.Send("POST", job + "/proposal");
                Assert.Equal(200, proposal.Status);
                var request = JsonSerializer.Serialize(new
                {
                    proposal_id = (string?)proposal.Body["proposal_id"], choice = "accept", comment
                });
                saved = await service.Send("POST", job + "/proposal/decision", body: request);
                Assert.Equal(200, saved.Status);
                Assert.Equal(comment, (string?)saved.Body["decision"]!["comment"]);
            }

            var source = new FixtureSource();
            await using var restarted = await ServiceFixture.Start(path, source);
            var read = await restarted.Send("GET", job + "/proposal");
            Assert.True(JsonNode.DeepEquals(saved.Body, read.Body));
            Assert.True(JsonNode.DeepEquals(status.Body, (await restarted.Send("GET", job)).Body));
            Assert.True(JsonNode.DeepEquals(report.Body, (await restarted.Send("GET", job + "/result")).Body));
            Assert.Equal(0, source.Requests);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
