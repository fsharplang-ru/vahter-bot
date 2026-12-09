namespace BotInfra

open System
open System.Diagnostics
open System.Threading
open System.Text.Json
open System.Threading.Tasks
open Azure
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
      AzureOcrKey: string
      DocumentIntelligenceEndpoint: string
      DocumentIntelligenceKey: string }

module BotOcrConfig =
    [<Literal>]
    let DefaultDeadlineSeconds = 5

module internal AzureOcrClient =
    let configure (options: Azure.Core.ClientOptions) (transport: HttpPipelineTransport | null) =
        options.Retry.MaxRetries <- 1
        options.Retry.NetworkTimeout <- TimeSpan.FromSeconds 3.
        if not (isNull (box transport)) then options.Transport <- transport

[<AbstractClass>]
type AzureOcr<'Client>(options: IOptions<BotOcrConfig>, logger: ILogger, dimensionError: string, skipReason: string) =
    let mutable warnedDisabled = false
    let mutable cached : (struct (string * string) * 'Client) option = None
    let gate = obj()

    let isCancellation (failure: exn) =
        match failure with
        | :? OperationCanceledException -> true
        | :? AggregateException as retries ->
            retries.Flatten().InnerExceptions |> Seq.exists (fun attempt -> attempt :? OperationCanceledException)
        | _ -> false

    let invalidDimensions (failure: RequestFailedException) =
        try
            use body = JsonDocument.Parse(failure.GetRawResponse().Content.ToMemory())
            body.RootElement.GetProperty("error").GetProperty("innererror").GetProperty("code").GetString() = dimensionError
        with _ -> false

    abstract Credentials: BotOcrConfig -> string * string
    abstract CreateClient: Uri * AzureKeyCredential -> 'Client
    abstract Read: 'Client * ReadOnlyMemory<byte> * CancellationToken -> Task<OcrAnalysis>

    member private this.Client(endpoint: string, key: string) =
        lock gate (fun () ->
            let want = struct (endpoint, key)
            match cached with
            | Some (have, client) when have = want -> client
            | _ ->
                let uri = Uri(endpoint.Trim())
                let origin = UriBuilder(uri.Scheme, uri.Host, uri.Port).Uri
                let client = this.CreateClient(origin, AzureKeyCredential(key))
                cached <- Some (want, client)
                client)

    interface IBotOcr with
        member this.AnalyzeImageBytes(imageBytes: ReadOnlyMemory<byte>) =
            task {
                let config = options.Value
                let endpoint, key = this.Credentials(config)
                if not config.OcrEnabled then
                    if not warnedDisabled then
                        logger.LogWarning("OCR is disabled (OCR_ENABLED setting is false); Azure OCR call skipped")
                        warnedDisabled <- true
                    return OcrResult.NoResult
                elif String.IsNullOrWhiteSpace endpoint || String.IsNullOrWhiteSpace key then
                    logger.LogWarning("OCR is enabled but Azure configuration is missing")
                    return OcrResult.NoResult
                else
                    // reset the once-flag so a later toggle back to disabled will warn again
                    warnedDisabled <- false
                    let seconds = config.DeadlineSeconds
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds(float seconds))
                    try
                        let client = this.Client(endpoint, key)
                        let! analysis = this.Read(client, imageBytes, deadline.Token)
                        if String.IsNullOrWhiteSpace analysis.Text then
                            logger.LogWarning("Azure OCR returned no readable text")
                        return OcrResult.Completed analysis
                    with
                    | failure when deadline.IsCancellationRequested && isCancellation failure ->
                        logger.LogWarning("Azure OCR exceeded its {DeadlineSeconds}-second deadline", seconds)
                        return OcrResult.TimedOut
                    | :? AggregateException as retries when retries.Flatten().InnerExceptions |> Seq.tryLast |> Option.exists isCancellation ->
                        logger.LogWarning(retries, "Azure OCR network request timed out after retries")
                        return OcrResult.TimedOut
                    | :? RequestFailedException as rfe when rfe.Status = 400 && invalidDimensions rfe ->
                        match Activity.Current with
                        | null -> ()
                        | activity -> %activity.SetTag("ocr.skipped", true).SetTag("ocr.skipReason", skipReason)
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
