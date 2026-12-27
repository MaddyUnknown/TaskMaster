using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaskMaster.API.BackgroundServices;
using TaskMaster.API.Configs;
using TaskMaster.API.Enums;
using TaskMaster.API.Interfaces.Repositories;
using TaskMaster.API.Interfaces.Services;
using TaskMaster.API.Models.Jobs;
using TaskMaster.Test.IntegrationTests.Abstracts;
using TaskMaster.Test.IntegrationTests.Data;

namespace TaskMaster.Test.IntegrationTests;

public class WorkerRecoveryTests : ProviderIntegrationTestBase
{
    [Test]
    public async Task WorkerClaimedJob_WhenWorkerStopsHeartbeating_ShouldBeReclaimedByAnotherWorkerAfterExpiry()
    {
        // Arrange
        const int workerExpirySeconds = 3;
        const int expiryCheckIntervalSeconds = 1;
        const int thirdPartyWorkerExpirySeconds = 60;

        var workerAId = Guid.Empty;
        var workerBId = Guid.Empty;
        var jobId = Guid.Empty;

        await ExecuteDbAsync(async db =>
        {
            var jobType = TestData.JobType();
            var workerA = TestData.Worker("worker-a", [jobType], workerExpirySeconds);
            var workerB = TestData.Worker("worker-b", [jobType], thirdPartyWorkerExpirySeconds);
            var job = TestData.Job(jobType);

            db.AddRange(jobType, workerA, workerB, job);
            await db.SaveChangesAsync();

            workerAId = workerA.WorkerPublicId;
            workerBId = workerB.WorkerPublicId;
            jobId = job.JobPublicId;
        });

        // Worker A claims the job and immediately sends a final heartbeat, then "crashes" (no more heartbeats).
        await using (var scope = ServiceProvider.CreateAsyncScope())
        {
            var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
            var claimedJobs = await jobService.GetNextWorkerJobsAsync(workerAId, 1);
            var claimed = claimedJobs.Single();

            Assert.That(claimed.JobId, Is.EqualTo(jobId));
            Assert.That(claimed.Status, Is.EqualTo(JobStatusEnum.InProgress));
        }

        DateTime workerAExpiresAt;
        await using (var scope = ServiceProvider.CreateAsyncScope())
        {
            var workerRepository = scope.ServiceProvider.GetRequiredService<IWorkerRepository>();
            var workerA = await workerRepository.UpdateWorkerExpiryAndReturnAsync(workerAId, workerExpirySeconds);

            Assert.That(workerA, Is.Not.Null);
            workerAExpiresAt = workerA!.WorkerExpiresAtTimestamp;
        }

        // While worker A's lease is still valid, worker B must not be able to claim the job.
        await using (var scope = ServiceProvider.CreateAsyncScope())
        {
            var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
            var prematureClaims = await jobService.GetNextWorkerJobsAsync(workerBId, 1);

            Assert.That(prematureClaims, Is.Empty, "Worker B claimed the job before worker A's lease expired.");
        }

        var backgroundService = new WorkerExpiryBackgroundService(
            ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WorkerConfig
            {
                HeartBeatIntervalSeconds = workerExpirySeconds - 1,
                WorkerExpiryIntervalSeconds = workerExpirySeconds,
                WorkerExpiryCheckIntervalSeconds = expiryCheckIntervalSeconds
            }),
            ServiceProvider.GetRequiredService<ILogger<WorkerExpiryBackgroundService>>());

        // Act: let the real expiry background service deactivate worker A and release its job,
        // while worker B keeps polling for work.
        var reclaimStopwatch = Stopwatch.StartNew();
        await backgroundService.StartAsync(CancellationToken.None);
        try
        {
            JobDetails? reclaimed = null;
            var deadline = DateTime.UtcNow.AddSeconds(15);

            while (DateTime.UtcNow < deadline)
            {
                await using var scope = ServiceProvider.CreateAsyncScope();
                var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
                reclaimed = (await jobService.GetNextWorkerJobsAsync(workerBId, 1)).FirstOrDefault();

                if (reclaimed is not null) break;

                await Task.Delay(100);
            }

            reclaimStopwatch.Stop();

            // Assert: the job is reclaimed, but only after the dead worker's lease expired.
            Assert.That(reclaimed, Is.Not.Null, "Worker B did not reclaim the job before the timeout.");
            Assert.That(reclaimed!.JobId, Is.EqualTo(jobId));
            Assert.That(reclaimed.Status, Is.EqualTo(JobStatusEnum.InProgress));
            Assert.That(reclaimStopwatch.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(workerExpirySeconds - 1)),
                "Job was reclaimed before the worker's heartbeat lease could have expired.");

            TestContext.Out.WriteLine(
                $"Job '{jobId}' was reclaimed by worker B after {reclaimStopwatch.Elapsed.TotalMilliseconds:F0} ms " +
                $"(worker A lease expired at {workerAExpiresAt:O}).");
        }
        finally
        {
            await backgroundService.StopAsync(CancellationToken.None);
            backgroundService.Dispose();
        }

        await ExecuteDbAsync(async db =>
        {
            var job = await db.Jobs.SingleAsync(j => j.JobPublicId == jobId);
            var workerA = await db.Workers.SingleAsync(w => w.WorkerPublicId == workerAId);
            var workerB = await db.Workers.SingleAsync(w => w.WorkerPublicId == workerBId);

            // There is no persisted attempt counter on Job; JobAssigned activities represent each claim attempt.
            var assignedActivities = await db.SystemActivities
                .Where(a => a.EntityId == jobId && a.ActivityType == ActivityType.JobAssigned)
                .OrderBy(a => a.Id)
                .ToListAsync();

            Assert.Multiple(() =>
            {
                Assert.That(workerA.Status, Is.EqualTo(WorkerStatusEnum.InActive));
                Assert.That(workerB.Status, Is.EqualTo(WorkerStatusEnum.Active));
                Assert.That(job.Status, Is.EqualTo(JobStatusEnum.InProgress));
                Assert.That(job.AssignedWorkerId, Is.EqualTo(workerB.Id));

                Assert.That(assignedActivities, Has.Count.EqualTo(2),
                    "Job should have exactly two assignment attempts (initial claim and one recovery claim).");
                Assert.That(assignedActivities[0].Message, Does.Contain("'worker-a'"));
                Assert.That(assignedActivities[1].Message, Does.Contain("'worker-b'"));
            });
        });
    }
}
