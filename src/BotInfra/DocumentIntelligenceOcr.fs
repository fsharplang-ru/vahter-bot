namespace BotInfra

open System
open System.Threading
open Azure
open Azure.Core.Pipeline
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open Azure.AI.DocumentIntelligence
open System.Diagnostics
open System.Threading.Tasks

module internal OcrPolling =
    let activitySource = new ActivitySource("BotInfra.Ocr")

    // Azure data-plane polling uses a one-second minimum and honors longer Retry-After headers.
    let private delayStrategy =
        { new Azure.Core.DelayStrategy(jitterFactor = 0.) with
            override _.GetNextDelayCore(_, _) = TimeSpan.FromSeconds 1. }

    let waitForCompletion (operation: Operation) (deadline: CancellationToken) =
        task {
            let mutable poll = 0
            while not operation.HasCompleted do
                let! response = operation.UpdateStatusAsync(deadline)
                poll <- poll + 1
                if not operation.HasCompleted then
                    let delay = delayStrategy.GetNextDelay(response, poll)
                    use wait = activitySource.StartActivity("azure-ocr.pollWait")
                    if not (isNull wait) then
                        %wait.SetTag("ocr.poll.attempt", poll)
                        %wait.SetTag("ocr.poll.delay_ms", delay.TotalMilliseconds)
                    try
                        do! Task.Delay(delay, deadline)
                    finally
                        if deadline.IsCancellationRequested && not (isNull wait) then
                            %wait.SetTag("ocr.deadline_exceeded", true)
        }

type DocumentIntelligenceOcr(options: IOptions<BotOcrConfig>, logger: ILogger<DocumentIntelligenceOcr>, transport: HttpPipelineTransport | null) =
    inherit AzureOcr<DocumentIntelligenceClient>(options, logger, "InvalidContentDimensions", "invalid-image-dimensions")

    new(options, logger) = DocumentIntelligenceOcr(options, logger, null)

    override _.Credentials(config) = config.DocumentIntelligenceEndpoint, config.DocumentIntelligenceKey

    override _.CreateClient(endpoint, key) =
        let settings = DocumentIntelligenceClientOptions()
        AzureOcrClient.configure settings transport
        DocumentIntelligenceClient(endpoint, key, settings)

    override _.Read(client, imageBytes, cancellation) = task {
        let! operation = client.AnalyzeDocumentAsync(WaitUntil.Started, "prebuilt-read", BinaryData.FromBytes(imageBytes), cancellation)
        do! OcrPolling.waitForCompletion operation cancellation
        let text = operation.Value.Content
        return { RawJson = operation.GetRawResponse().Content.ToString()
                 Text = if String.IsNullOrWhiteSpace text then null else text }
    }
