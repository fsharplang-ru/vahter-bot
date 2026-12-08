namespace BotInfra

open System
open System.Diagnostics
open System.Threading
open System.Text.Json
open System.Threading.Tasks
open Azure
open Azure.AI.DocumentIntelligence
open Azure.Core.Pipeline
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options

/// Completed OCR operation JSON and recognized text.
type OcrAnalysis =
    { RawJson: string
      Text: string }

[<RequireQualifiedAccess>]
type OcrResult =
    | Completed of OcrAnalysis
    | NoResult
    | TimedOut

[<AllowNullLiteral>]
type IBotOcr =
    abstract member AnalyzeImageBytes: imageBytes: ReadOnlyMemory<byte> -> Task<OcrResult>

/// Configuration for the shared OCR service. Bots populate from their own config records.
type BotOcrConfig =
    { OcrEnabled: bool
      DeadlineSeconds: int
      OcrMaxFileSizeBytes: int64
      AzureOcrEndpoint: string
      AzureOcrKey: string }

module BotOcrConfig =
    [<Literal>]
    let DefaultDeadlineSeconds = 5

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

type AzureBotOcr(options: IOptions<BotOcrConfig>, logger: ILogger<AzureBotOcr>, transport: HttpPipelineTransport | null) =
    let mutable warnedDisabled = false

    let gate = obj()
    let mutable cached : (struct (string * string) * DocumentIntelligenceClient) option = None

    let endpointBase (raw: string) : Uri =
        let u = Uri(raw.Trim())
        UriBuilder(u.Scheme, u.Host, u.Port).Uri

    let getClient (endpoint: string) (key: string) : DocumentIntelligenceClient =
        let want = struct (endpoint, key)
        match cached with
        | Some (have, c) when have = want -> c
        | _ ->
            lock gate (fun () ->
                match cached with
                | Some (have, c) when have = want -> c
                | _ ->
                    let opts = DocumentIntelligenceClientOptions()
                    opts.Retry.MaxRetries <- 1
                    opts.Retry.NetworkTimeout <- TimeSpan.FromSeconds 3.
                    if not (isNull (box transport)) then
                        opts.Transport <- transport
                    let c = DocumentIntelligenceClient(endpointBase endpoint, AzureKeyCredential(key), opts)
                    cached <- Some (want, c)
                    c)

    let isCancellation (failure: exn) =
        match failure with
        | :? OperationCanceledException -> true
        | :? AggregateException as retries ->
            retries.Flatten().InnerExceptions |> Seq.exists (fun attempt -> attempt :? OperationCanceledException)
        | _ -> false

    let hasInvalidDimensions (failure: RequestFailedException) =
        try
            use body = JsonDocument.Parse(failure.GetRawResponse().Content.ToMemory())
            let data = BinaryData.FromString(body.RootElement.GetProperty("error").GetRawText())
            let error = System.ClientModel.Primitives.ModelReaderWriter.Read<DocumentIntelligenceError>(data)
            not (isNull error.InnerError) && error.InnerError.Code = "InvalidContentDimensions"
        with _ -> false

    interface IBotOcr with
        member _.AnalyzeImageBytes(imageBytes: ReadOnlyMemory<byte>) =
            task {
                let config = options.Value
                if not config.OcrEnabled then
                    if not warnedDisabled then
                        logger.LogWarning("OCR is disabled (OCR_ENABLED setting is false); Azure OCR call skipped")
                        warnedDisabled <- true
                    return OcrResult.NoResult
                elif String.IsNullOrWhiteSpace config.AzureOcrEndpoint || String.IsNullOrWhiteSpace config.AzureOcrKey then
                    logger.LogWarning("OCR is enabled but Azure configuration is missing")
                    return OcrResult.NoResult
                else
                    // reset the once-flag so a later toggle back to disabled will warn again
                    warnedDisabled <- false
                    let seconds = config.DeadlineSeconds
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds(float seconds))
                    try
                        let client = getClient config.AzureOcrEndpoint config.AzureOcrKey
                        let! operation =
                            client.AnalyzeDocumentAsync(WaitUntil.Started, "prebuilt-read", BinaryData.FromBytes(imageBytes), deadline.Token)
                        do! OcrPolling.waitForCompletion operation deadline.Token
                        let content = operation.Value.Content
                        let text = if String.IsNullOrWhiteSpace content then null else content
                        if isNull text then
                            logger.LogWarning("Azure OCR returned no readable text")
                        let rawJson = operation.GetRawResponse().Content.ToString()
                        return OcrResult.Completed { RawJson = rawJson; Text = text }
                    with
                    | failure when deadline.IsCancellationRequested && isCancellation failure ->
                        logger.LogWarning("Azure OCR exceeded its {DeadlineSeconds}-second deadline", seconds)
                        return OcrResult.TimedOut
                    | :? AggregateException as retries when retries.Flatten().InnerExceptions |> Seq.tryLast |> Option.exists isCancellation ->
                        logger.LogWarning(retries, "Azure OCR network request timed out after retries")
                        return OcrResult.TimedOut
                    | :? RequestFailedException as rfe when rfe.Status = 400 && hasInvalidDimensions rfe ->
                        match Activity.Current with
                        | null -> ()
                        | activity -> activity.SetTag("ocr.skipped", true).SetTag("ocr.skipReason", "invalid-image-dimensions") |> ignore
                        logger.LogDebug("Skipping OCR: image dimensions are outside Azure's supported range")
                        return OcrResult.NoResult
                    | :? RequestFailedException as rfe when rfe.Status > 0 ->
                        // A local barcode can still be usable after an HTTP error.
                        logger.LogError(rfe, "Azure OCR returned HTTP {Status}", rfe.Status)
                        return OcrResult.NoResult
                    | ex ->
                        // Preserve the transport exception so callers can distinguish backend failure from empty text.
                        logger.LogWarning(ex, "Failed to reach Azure OCR")
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex)
                        return OcrResult.NoResult
            }
