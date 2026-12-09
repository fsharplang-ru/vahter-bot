namespace BotInfra

open System
open Azure
open Azure.Core.Pipeline
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open Azure.AI.Vision.ImageAnalysis

type VisionOcr(options: IOptions<BotOcrConfig>, logger: ILogger<VisionOcr>, transport: HttpPipelineTransport | null) =
    inherit AzureOcr<ImageAnalysisClient>(options, logger, "InvalidImageSize", "image-too-small")

    new(options, logger) = VisionOcr(options, logger, null)

    override _.Credentials(config) = config.AzureOcrEndpoint, config.AzureOcrKey

    override _.CreateClient(endpoint, key) =
        let settings = ImageAnalysisClientOptions()
        AzureOcrClient.configure settings transport
        ImageAnalysisClient(endpoint, key, settings)

    override _.Read(client, imageBytes, cancellation) = task {
        let! response = client.AnalyzeAsync(BinaryData.FromBytes(imageBytes), VisualFeatures.Read, cancellationToken = cancellation)
        let read = response.Value.Read
        let text =
            if isNull read then null
            else
                read.Blocks
                |> Seq.collect (fun block -> block.Lines)
                |> Seq.map (fun line -> line.Text)
                |> Seq.filter (String.IsNullOrWhiteSpace >> not)
                |> String.concat Environment.NewLine
        return { RawJson = response.GetRawResponse().Content.ToString()
                 Text = if String.IsNullOrWhiteSpace text then null else text }
    }
