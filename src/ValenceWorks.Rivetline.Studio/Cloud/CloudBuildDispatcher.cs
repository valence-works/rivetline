using Azure;
using Azure.Messaging.ServiceBus;
using Npgsql;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed class CloudBuildDispatcher(ServiceBusClient bus, AzureBatchBuildRunner runner, CloudBuildJobs jobs,
    NpgsqlDataSource data, IConfiguration config, ILogger<CloudBuildDispatcher> logger) : BackgroundService
{
    private readonly string queue = config["Cloud:BuildQueue"] ?? "builds";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var producer = bus.CreateSender(queue);
        await using var processor = bus.CreateProcessor(queue, new ServiceBusProcessorOptions
        {
            AutoCompleteMessages = false,
            MaxAutoLockRenewalDuration = TimeSpan.FromMinutes(40),
            MaxConcurrentCalls = 1
        });
        processor.ProcessMessageAsync += BuildAsync;
        processor.ProcessErrorAsync += error =>
        {
            logger.LogWarning("A Service Bus operation failed at {Source}.", error.ErrorSource);
            return Task.CompletedTask;
        };
        await processor.StartProcessingAsync(stoppingToken);
        using var interval = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                foreach (var job in await jobs.DueAsync(stoppingToken))
                {
                    var message = new ServiceBusMessage(BinaryData.FromObjectAsJson(job, CloudBuildJobs.Json))
                    {
                        MessageId = job.Build.ToString("N"),
                        ContentType = "application/json"
                    };
                    await producer.SendMessageAsync(message, stoppingToken);
                    await jobs.NudgeLaterAsync(job, stoppingToken);
                }
            }
            catch (Exception error) when (error is ServiceBusException or NpgsqlException)
            {
                logger.LogWarning("Rivetline could not dispatch pending builds. The durable records will be retried.");
            }
        } while (await interval.WaitForNextTickAsync(stoppingToken));
    }

    private async Task BuildAsync(ProcessMessageEventArgs args)
    {
        var job = args.Message.Body.ToObjectFromJson<CloudBuildMessage>(CloudBuildJobs.Json)
            ?? throw new InvalidDataException("A build message did not identify a build.");
        var token = args.CancellationToken;
        await using var connection = await data.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var claim = connection.CreateCommand();
        claim.Transaction = transaction;
        claim.CommandText = "SELECT pg_try_advisory_xact_lock(hashtextextended($1, 773055))";
        claim.Parameters.AddWithValue(job.Build.ToString("N"));

        if (await claim.ExecuteScalarAsync(token) is not true)
        {
            await args.CompleteMessageAsync(args.Message, token);
            return;
        }

        var build = await jobs.GetAsync(job, token);
        if (build?.Status is not (BuildStatus.Queued or BuildStatus.Running))
        {
            await args.CompleteMessageAsync(args.Message, token);
            return;
        }

        var running = build.Record(BuildStep.Dispatching) with { Status = BuildStatus.Running, Phase = null };
        await jobs.SaveAsync(job, running, token);
        try
        {
            var output = jobs.Blob(job.Workspace, job.Build, "output.zip");
            if (!(await output.ExistsAsync(token)).Value)
            {
                var locations = await jobs.TaskLocationsAsync(job, token);
                // A failed Batch task cannot be submitted again under its completed job or reservation.
                var reservation = running.RecoveryJobId is null ? await jobs.ReservationAsync(job, token) : null;
                if (reservation is null) await jobs.RetireIdleReviewAsync(runner, token);
                await runner.ExecuteAsync(running.RecoveryJobId ?? job.Build, locations.Image, locations.Input, locations.Output, token, async line =>
                {
                    var updated = running.Append(line);
                    if (updated == running) return;
                    running = updated;
                    await jobs.SaveAsync(job, running, token);
                }, reservation);
            }
            running = running.Record(BuildStep.Collecting);
            await jobs.SaveAsync(job, running, token);
            var receipt = await jobs.PublishOutputAsync(job, running, token);
            await jobs.SaveAsync(job, running.Record(BuildStep.Verified) with
            {
                Status = BuildStatus.Verified,
                Phase = DistributionBuildPhase.Completion,
                Receipt = receipt
            }, token);
        }
        catch (Exception failure) when (failure is HttpRequestException or RequestFailedException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            logger.LogWarning("Isolated build {Build} failed with {FailureType}.", job.Build, failure.GetType().Name);
            await jobs.SaveAsync(job, running.Record(BuildStep.Failed) with
            {
                Status = BuildStatus.Failed,
                Failure = new DistributionBuildFailure(DistributionBuildPhase.Assembly, null, DistributionFailureCategory.Integrity,
                    "The hosted worker could not produce and verify a complete distribution.")
            }, token);
        }
        await transaction.CommitAsync(token);
        await args.CompleteMessageAsync(args.Message, token);
    }
}
