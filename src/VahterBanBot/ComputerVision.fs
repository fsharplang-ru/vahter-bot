module VahterBanBot.ComputerVision

open System
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open VahterBanBot.Types
open BotInfra

[<AllowNullLiteral>]
type IComputerVision =
    abstract member AnalyzeImageUrl: url: string -> Task<OcrAnalysis | null>

/// Adapter that delegates to the shared IBotOcr (bytes-based) by downloading the file first.
type BotOcrComputerVision(botOcr: IBotOcr, tg: ITelegramApi, logger: ILogger<BotOcrComputerVision>) =
    interface IComputerVision with
        member _.AnalyzeImageUrl(url: string) = task {
            if isNull botOcr then
                return (null: OcrAnalysis | null)
            else
                try
                    // Extract file path from Telegram URL and download via bot client
                    // URL format: {apiBase}/file/bot{token}/{filePath}
                    let filePathStart = url.IndexOf("/file/bot")
                    if filePathStart < 0 then
                        logger.LogWarning("Unexpected file URL format: {Url}", url)
                        return (null: OcrAnalysis | null)
                    else
                        // After /file/bot{token}/ is the file path
                        let afterBot = url.Substring(filePathStart + "/file/bot".Length)
                        let slashIdx = afterBot.IndexOf('/')
                        if slashIdx < 0 then
                            logger.LogWarning("Cannot extract file path from URL: {Url}", url)
                            return (null: OcrAnalysis | null)
                        else
                            let filePath = afterBot.Substring(slashIdx + 1)
                            let! fileBytes = tg.DownloadFile filePath
                            let bytes = ReadOnlyMemory<byte>(StickerOcr.prepareReadImage fileBytes)
                            let! result = botOcr.AnalyzeImageBytes(bytes)
                            match result with
                            | OcrResult.Completed analysis -> return analysis
                            | OcrResult.NoResult | OcrResult.TimedOut -> return (null: OcrAnalysis | null)
                with ex ->
                    logger.LogError("Failed to download or OCR Telegram file ({ErrorType})", ex.GetType().Name)
                    return (null: OcrAnalysis | null)
        }
