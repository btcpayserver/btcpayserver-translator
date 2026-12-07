using System.Threading;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BTCPayTranslator.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BTCPayTranslator.Services;

public class TranslationOrchestrator
{
    private readonly ITranslationService _translationService;
    private readonly TranslationExtractor _extractor;
    private readonly FileWriter _fileWriter;
    private readonly IConfiguration _configuration;
    private readonly ILogger<TranslationOrchestrator> _logger;

    public TranslationOrchestrator(
        ITranslationService translationService,
        TranslationExtractor extractor,
        FileWriter fileWriter,
        IConfiguration configuration,
        ILogger<TranslationOrchestrator> logger)
    {
        _translationService = translationService;
        _extractor = extractor;
        _fileWriter = fileWriter;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<Dictionary<string, string>> GetSourceTranslationsAsync()
    {
        var btcpayUrl = _configuration["Translation:BTCPayUrl"];
        if (!string.IsNullOrWhiteSpace(btcpayUrl))
        {
            _logger.LogInformation("BTCPay Server URL configured — fetching translations from {Url}", btcpayUrl);
            return await _extractor.ExtractFromBTCPayServerAsync(btcpayUrl);
        }

        var inputFile = _configuration["Translation:InputFile"] ??
                        "https://raw.githubusercontent.com/btcpayserver/btcpayserver/master/BTCPayServer/Plugins/Translations/Translations.Default.cs";
        _logger.LogInformation("Fetching translations from file/URL: {Source}", inputFile);
        return await _extractor.ExtractFromDefaultFileAsync(inputFile);
    }

    public async Task<bool> TranslateToLanguageAsync(string languageCode, bool forceRetranslate = false)
    {
        try
        {
            var languageInfo = SupportedLanguages.GetLanguageInfo(languageCode);
            if (languageInfo == null)
            {
                LogUnsupportedLanguage(languageCode);
                return false;
            }

            _logger.LogInformation("Starting translation to {Language} ({NativeName})", 
                languageInfo.Name, languageInfo.NativeName);

            var sourceTranslations = await GetSourceTranslationsAsync();

            // Determine output paths
            var outputDir = _configuration["Translation:OutputDirectory"] ?? 
                           "../BTCPayServer/translations";
            var outputPath = Path.Combine(outputDir, $"{languageInfo.Name.ToLower()}.json");

            // Load existing translations if they exist
            var existingTranslations = await _fileWriter.LoadExistingBackendTranslationsAsync(outputPath);

            // Determine what needs to be translated
            Dictionary<string, string> translationsToProcess;
            if (forceRetranslate)
            {
                translationsToProcess = sourceTranslations;
                _logger.LogInformation("Force retranslate mode: processing all {Count} translations", 
                    sourceTranslations.Count);
            }
            else
            {
                translationsToProcess = _extractor.GetTranslationsToUpdate(sourceTranslations, existingTranslations);
                if (translationsToProcess.Count == 0)
                {
                    _logger.LogInformation("No new translations needed for {Language}", languageInfo.Name);
                    return true;
                }
            }

            // Prepare translation requests for ALL translations
            var batchSize = _configuration.GetValue<int>("Translation:BatchSize", 50);
            var requests = translationsToProcess
                .Select(t => new TranslationRequest(t.Key, t.Value, languageInfo.Name))
                .ToList();

            // Process translations in batches
            var allResults = new List<TranslationResponse>();
            for (int i = 0; i < requests.Count; i += batchSize)
            {
                var batch = requests.Skip(i).Take(batchSize).ToList();
                _logger.LogInformation("Processing batch {CurrentBatch}/{TotalBatches} ({Count} items)", 
                    (i / batchSize) + 1, (int)Math.Ceiling((double)requests.Count / batchSize), batch.Count);

                var batchRequest = new BatchTranslationRequest(batch, languageInfo.Name, languageInfo.NativeName);
                var batchResponse = await _translationService.TranslateBatchAsync(batchRequest);
                allResults.AddRange(batchResponse.Results);

                // Add delay between batches to be respectful to the API
                if (i + batchSize < requests.Count)
                {
                    var delay = _configuration.GetValue<int>("Translation:DelayBetweenRequests", 1000);
                    await Task.Delay(delay);
                }
            }

            // Process results
            var newTranslations = allResults
                .Where(r => r.Success)
                .ToDictionary(r => r.Key, r => r.TranslatedText);

            var finalTranslations = _extractor.MergeTranslations(existingTranslations, newTranslations);

            // Write backend translation file (simple JSON format)
            await _fileWriter.WriteBackendTranslationFileAsync(
                outputPath, languageInfo, finalTranslations);

            // Write summary report
            var summaryResponse = new BatchTranslationResponse(
                allResults, 
                allResults.Count(r => r.Success), 
                allResults.Count(r => !r.Success),
                TimeSpan.Zero);

            await _fileWriter.WriteSummaryReportAsync(
                outputPath, languageInfo.Name, summaryResponse, finalTranslations);

            var successRate = (double)newTranslations.Count / translationsToProcess.Count * 100;
            _logger.LogInformation(
                "Translation completed for {Language}: {SuccessCount}/{TotalCount} successful ({SuccessRate:F1}%)",
                languageInfo.Name, newTranslations.Count, translationsToProcess.Count, successRate);

            return successRate > 80; // Consider successful if >80% success rate
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during translation process for language {LanguageCode}", languageCode);
            return false;
        }
    }

    public async Task<Dictionary<string, bool>> TranslateToMultipleLanguagesAsync(
        IEnumerable<string> languageCodes,
        bool forceRetranslate = false,
        bool continueOnError = true)
    {
        var results = new Dictionary<string, bool>();

        foreach (var languageCode in languageCodes)
        {
            try
            {
                _logger.LogInformation("Starting translation for language: {LanguageCode}", languageCode);
                var success = await TranslateToLanguageAsync(languageCode, forceRetranslate);
                results[languageCode] = success;

                if (!success && !continueOnError)
                {
                    _logger.LogWarning("Translation failed for {LanguageCode}, stopping batch process", languageCode);
                    break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error translating language {LanguageCode}", languageCode);
                results[languageCode] = false;

                if (!continueOnError)
                {
                    break;
                }
            }
        }

        var totalLanguages = results.Count;
        var successfulLanguages = results.Values.Count(success => success);
        _logger.LogInformation("Batch translation completed: {SuccessCount}/{TotalCount} languages successful",
            successfulLanguages, totalLanguages);

        return results;
    }

    public async Task<bool> UpdateLanguageAsync(string languageCode)
    {
        try
        {
            var languageInfo = SupportedLanguages.GetLanguageInfo(languageCode);
            if (languageInfo == null)
            {
                LogUnsupportedLanguage(languageCode);
                return false;
            }

            _logger.LogInformation("Starting update for {Language} ({NativeName})", 
                languageInfo.Name, languageInfo.NativeName);

            var sourceTranslations = await GetSourceTranslationsAsync();
            _logger.LogInformation("Found {Count} strings in source", sourceTranslations.Count);

            // Determine output path
            var outputDir = _configuration["Translation:OutputDirectory"] ?? "translations";
            var outputPath = Path.Combine(outputDir, $"{languageInfo.Name.ToLower()}.json");

            // Load existing translations
            if (!File.Exists(outputPath))
            {
                _logger.LogError("Translation file not found: {OutputPath}. Use 'translate' command to create it first.", outputPath);
                return false;
            }

            var existingTranslations = await _fileWriter.LoadExistingBackendTranslationsAsync(outputPath);
            _logger.LogInformation("Loaded {Count} existing translations", existingTranslations.Count);

            // Find what's new, what's deleted, and what's unchanged
            var newKeys = sourceTranslations.Keys.Except(existingTranslations.Keys).ToList();
            var deletedKeys = existingTranslations.Keys.Except(sourceTranslations.Keys).Where(k => !IsMetadataKey(k)).ToList();
            var unchangedKeys = existingTranslations.Keys.Intersect(sourceTranslations.Keys).ToList();

            _logger.LogInformation("Analysis: {NewCount} new strings, {DeletedCount} deleted strings, {UnchangedCount} unchanged strings",
                newKeys.Count, deletedKeys.Count, unchangedKeys.Count);

            if (newKeys.Count == 0 && deletedKeys.Count == 0)
            {
                _logger.LogInformation("No updates needed. Translation file is up to date.");
                return true;
            }

            // Translate only new strings
            var translationsToProcess = newKeys.ToDictionary(k => k, k => sourceTranslations[k]);
            
            if (translationsToProcess.Count > 0)
            {
                _logger.LogInformation("Translating {Count} new strings...", translationsToProcess.Count);

                var batchSize = _configuration.GetValue<int>("Translation:BatchSize", 50);
                var requests = translationsToProcess
                    .Select(t => new TranslationRequest(t.Key, t.Value, languageInfo.Name))
                    .ToList();

                var allResults = new List<TranslationResponse>();
                for (int i = 0; i < requests.Count; i += batchSize)
                {
                    var batch = requests.Skip(i).Take(batchSize).ToList();
                    _logger.LogInformation("Processing batch {CurrentBatch}/{TotalBatches} ({Count} items)", 
                        (i / batchSize) + 1, (int)Math.Ceiling((double)requests.Count / batchSize), batch.Count);

                    var batchRequest = new BatchTranslationRequest(batch, languageInfo.Name, languageInfo.NativeName);
                    var batchResponse = await _translationService.TranslateBatchAsync(batchRequest);
                    allResults.AddRange(batchResponse.Results);

                    if (i + batchSize < requests.Count)
                    {
                        var delay = _configuration.GetValue<int>("Translation:DelayBetweenRequests", 1000);
                        await Task.Delay(delay);
                    }
                }

                var newTranslations = allResults
                    .Where(r => r.Success)
                    .ToDictionary(r => r.Key, r => r.TranslatedText);

                _logger.LogInformation("Successfully translated {SuccessCount}/{TotalCount} new strings",
                    newTranslations.Count, translationsToProcess.Count);

                // Merge new translations with existing ones
                foreach (var newTranslation in newTranslations)
                {
                    existingTranslations[newTranslation.Key] = newTranslation.Value;
                }
            }

            // Remove deleted keys
            foreach (var deletedKey in deletedKeys)
            {
                existingTranslations.Remove(deletedKey);
                _logger.LogDebug("Removed deleted key: {Key}", deletedKey);
            }

            // Rebuild the final dictionary in the same order as source
            var finalTranslations = existingTranslations.Where(kv => IsMetadataKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            foreach (var sourceKey in sourceTranslations.Keys)
            {
                if (existingTranslations.ContainsKey(sourceKey))
                {
                    finalTranslations[sourceKey] = existingTranslations[sourceKey];
                }
            }

            // Write updated translation file
            await _fileWriter.WriteBackendTranslationFileAsync(
                outputPath, languageInfo, finalTranslations);

            _logger.LogInformation(
                "Update completed for {Language}: {TotalCount} total strings ({NewCount} added, {DeletedCount} removed)",
                languageInfo.Name, finalTranslations.Count, newKeys.Count, deletedKeys.Count);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during update process for language {LanguageCode}", languageCode);
            return false;
        }
    }

    public async Task<Dictionary<string, bool>> UpdateMultipleLanguagesAsync(
        IEnumerable<string> languageCodes,
        bool continueOnError = true)
    {
        var results = new Dictionary<string, bool>();

        foreach (var languageCode in languageCodes)
        {
            try
            {
                _logger.LogInformation("Starting update for language: {LanguageCode}", languageCode);
                var success = await UpdateLanguageAsync(languageCode);
                results[languageCode] = success;

                if (!success && !continueOnError)
                {
                    _logger.LogWarning("Update failed for {LanguageCode}, stopping batch process", languageCode);
                    break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating language {LanguageCode}", languageCode);
                results[languageCode] = false;

                if (!continueOnError)
                {
                    break;
                }
            }
        }

        var totalLanguages = results.Count;
        var successfulLanguages = results.Values.Count(success => success);
        _logger.LogInformation("Batch update completed: {SuccessCount}/{TotalCount} languages successful",
            successfulLanguages, totalLanguages);

        return results;
    }

    public async Task<Dictionary<string, bool>?> UpdateAllLanguagesAsync(bool continueOnError = true)
    {
        try
        {
            var outputDir = _configuration["Translation:OutputDirectory"] ?? "translations";

            if (!Directory.Exists(outputDir))
            {
                _logger.LogError("Translation directory not found: {OutputDir}", outputDir);
                return null;
            }

            var translationFiles = Directory.GetFiles(outputDir, "*.json");

            if (translationFiles.Length == 0)
            {
                _logger.LogWarning("No translation files found in {OutputDir}", outputDir);
                return null;
            }

            _logger.LogInformation("Found {Count} translation files to update", translationFiles.Length);

            var languageCodes = new List<string>();
            var skipped = 0;
            foreach (var filePath in translationFiles)
            {
                var fileName = Path.GetFileNameWithoutExtension(filePath);

                var languageInfo = SupportedLanguages.GetLanguageInfoByName(fileName);
                if (languageInfo is null)
                {
                    _logger.LogWarning("  - {FileName} -> Unknown language, skipping", fileName);
                    continue;
                }
                var existing = await _fileWriter.LoadExistingBackendTranslationsAsync(filePath);
                if (existing.TryGetValue("_scope", out var scope) && scope == "checkout")
                {
                    _logger.LogInformation("  - {FileName} -> checkout-only pack, skipping. Use 'update --language {Code}' to complete it",
                        fileName, languageInfo.Code);
                    skipped++;
                    continue;
                }
                languageCodes.Add(languageInfo.Code);
                _logger.LogInformation("  - {FileName} -> {LanguageCode} ({LanguageName})", fileName, languageInfo.Code, languageInfo.Name);
            }

            if (languageCodes.Count == 0)
            {
                if (skipped > 0)
                {
                    _logger.LogInformation("Nothing to update: all {Count} packs are checkout-only", skipped);
                    return new Dictionary<string, bool>();
                }
                _logger.LogError("No valid language files found to update");
                return null;
            }

            _logger.LogInformation("Starting update for {Count} languages", languageCodes.Count);
            var sourceTranslations = await GetSourceTranslationsAsync();
            _logger.LogInformation("Found {Count} strings in source", sourceTranslations.Count);

            return await UpdateMultipleLanguagesWithSourceAsync(languageCodes, sourceTranslations, continueOnError);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during update-all process");
            return null; // CHANGED
        }
    }

    private async Task<Dictionary<string, bool>> UpdateMultipleLanguagesWithSourceAsync(
        IEnumerable<string> languageCodes,
        Dictionary<string, string> sourceTranslations,
        bool continueOnError = true)
    {
        var results = new Dictionary<string, bool>();

        foreach (var languageCode in languageCodes)
        {
            try
            {
                _logger.LogInformation("Starting update for language: {LanguageCode}", languageCode);
                var success = await UpdateLanguageWithSourceAsync(languageCode, sourceTranslations);
                results[languageCode] = success;

                if (!success && !continueOnError)
                {
                    _logger.LogWarning("Update failed for {LanguageCode}, stopping batch process", languageCode);
                    break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating language {LanguageCode}", languageCode);
                results[languageCode] = false;

                if (!continueOnError)
                {
                    break;
                }
            }
        }

        var totalLanguages = results.Count;
        var successfulLanguages = results.Values.Count(success => success);
        _logger.LogInformation("Batch update completed: {SuccessCount}/{TotalCount} languages successful",
            successfulLanguages, totalLanguages);

        return results;
    }

    private async Task<bool> UpdateLanguageWithSourceAsync(string languageCode, Dictionary<string, string> sourceTranslations)
    {
        try
        {
            var languageInfo = SupportedLanguages.GetLanguageInfo(languageCode);
            if (languageInfo == null)
            {
                LogUnsupportedLanguage(languageCode);
                return false;
            }

            var outputDir = _configuration["Translation:OutputDirectory"] ?? "translations";
            var outputPath = Path.Combine(outputDir, $"{languageInfo.Name.ToLower()}.json");

            if (!File.Exists(outputPath))
            {
                _logger.LogError("Translation file not found: {OutputPath}", outputPath);
                return false;
            }

            var existingTranslations = await _fileWriter.LoadExistingBackendTranslationsAsync(outputPath);
            _logger.LogInformation("Loaded {Count} existing translations for {Language}", existingTranslations.Count, languageInfo.Name);

            var newKeys = sourceTranslations.Keys.Except(existingTranslations.Keys).ToList();
            var deletedKeys = existingTranslations.Keys.Except(sourceTranslations.Keys).Where(k => !IsMetadataKey(k)).ToList();

            _logger.LogInformation("{Language}: {NewCount} new, {DeletedCount} deleted, {UnchangedCount} unchanged",
                languageInfo.Name, newKeys.Count, deletedKeys.Count, existingTranslations.Keys.Intersect(sourceTranslations.Keys).Count());

            if (newKeys.Count == 0 && deletedKeys.Count == 0)
            {
                _logger.LogInformation("{Language} is up to date", languageInfo.Name);
                return true;
            }

            var translationsToProcess = newKeys.ToDictionary(k => k, k => sourceTranslations[k]);
            
            if (translationsToProcess.Count > 0)
            {
                _logger.LogInformation("Translating {Count} new strings for {Language}...", translationsToProcess.Count, languageInfo.Name);

                var batchSize = _configuration.GetValue<int>("Translation:BatchSize", 50);
                var requests = translationsToProcess
                    .Select(t => new TranslationRequest(t.Key, t.Value, languageInfo.Name))
                    .ToList();

                var allResults = new List<TranslationResponse>();
                for (int i = 0; i < requests.Count; i += batchSize)
                {
                    var batch = requests.Skip(i).Take(batchSize).ToList();
                    _logger.LogInformation("Processing batch {CurrentBatch}/{TotalBatches} ({Count} items)", 
                        (i / batchSize) + 1, (int)Math.Ceiling((double)requests.Count / batchSize), batch.Count);

                    var batchRequest = new BatchTranslationRequest(batch, languageInfo.Name, languageInfo.NativeName);
                    var batchResponse = await _translationService.TranslateBatchAsync(batchRequest);
                    allResults.AddRange(batchResponse.Results);

                    if (i + batchSize < requests.Count)
                    {
                        var delay = _configuration.GetValue<int>("Translation:DelayBetweenRequests", 1000);
                        await Task.Delay(delay);
                    }
                }

                var newTranslations = allResults
                    .Where(r => r.Success)
                    .ToDictionary(r => r.Key, r => r.TranslatedText);

                _logger.LogInformation("Successfully translated {SuccessCount}/{TotalCount} new strings for {Language}",
                    newTranslations.Count, translationsToProcess.Count, languageInfo.Name);

                foreach (var newTranslation in newTranslations)
                {
                    existingTranslations[newTranslation.Key] = newTranslation.Value;
                }
            }

            foreach (var deletedKey in deletedKeys)
            {
                existingTranslations.Remove(deletedKey);
            }

            var finalTranslations = existingTranslations.Where(kv => IsMetadataKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            foreach (var sourceKey in sourceTranslations.Keys)
            {
                if (existingTranslations.ContainsKey(sourceKey))
                {
                    finalTranslations[sourceKey] = existingTranslations[sourceKey];
                }
            }

            await _fileWriter.WriteBackendTranslationFileAsync(
                outputPath, languageInfo, finalTranslations);

            _logger.LogInformation(
                "{Language} updated: {TotalCount} total strings ({NewCount} added, {DeletedCount} removed)",
                languageInfo.Name, finalTranslations.Count, newKeys.Count, deletedKeys.Count);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during update process for language {LanguageCode}", languageCode);
            return false;
        }
    }

    // Keys starting with "_" (like _maintainer) are notes about the pack, not BTCPay strings. Update must never delete them.
    private static bool IsMetadataKey(string key) => key.StartsWith('_');

    private void LogUnsupportedLanguage(string languageCode)
    {
        var suggestions = SupportedLanguages.SuggestCodes(languageCode).ToList();
        if (suggestions.Count > 0)
            _logger.LogError("Unsupported language code: {LanguageCode}. Did you mean: {Suggestions}?",
                languageCode, string.Join(", ", suggestions));
        else
            _logger.LogError("Unsupported language code: {LanguageCode}. Run list-languages to see supported codes.",
                languageCode);
    }

    /// <summary>
    /// Inserts newly-added English source keys into existing translation files as English placeholders,
    /// without translating and without removing any keys. Existing entries are preserved byte-for-byte.
    /// </summary>
    /// <param name="languageCodes">Optional filter; null/empty refreshes every discovered file.</param>
    public async Task<RefreshResult> RefreshKeysAsync(IEnumerable<string>? languageCodes = null)
    {
        var addedByFile = new Dictionary<string, int>();

        var outputDir = _configuration["Translation:OutputDirectory"] ?? "translations";
        if (!Directory.Exists(outputDir))
        {
            _logger.LogError("Translation directory not found: {OutputDir}", outputDir);
            return new RefreshResult(0, 0, 0, addedByFile);
        }

        var filterCodes = languageCodes is null
            ? null
            : languageCodes.Where(c => !string.IsNullOrWhiteSpace(c))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (filterCodes is { Count: 0 })
            filterCodes = null;

        if (filterCodes != null)
        {
            foreach (var unknown in filterCodes.Where(c => SupportedLanguages.GetLanguageInfo(c) is null))
                LogUnsupportedLanguage(unknown);
        }

        var sourceTranslations = await GetSourceTranslationsAsync();
        _logger.LogInformation("Found {Count} strings in source", sourceTranslations.Count);

        var translationFiles = Directory.GetFiles(outputDir, "*.json")
            .Where(p => !p.EndsWith(".report.json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p)
            .ToList();

        var processed = 0;
        var skipped = 0;
        var totalAdded = 0;

        foreach (var filePath in translationFiles)
        {
            var fileName = Path.GetFileNameWithoutExtension(filePath);
            var match = SupportedLanguages.GetLanguageInfoByName(fileName);
            if (match is null)
            {
                _logger.LogWarning("  - {FileName} -> Unknown language, skipping", fileName);
                skipped++;
                continue;
            }

            var code = match.Code;
            if (filterCodes != null && !filterCodes.Contains(code))
                continue;
            
            try
            {
                var added = await _fileWriter.InsertMissingKeysAsync(filePath, sourceTranslations);
                addedByFile[Path.GetFileName(filePath)] = added;
                totalAdded += added;
                processed++;
                _logger.LogInformation("  {FileName}: +{Added}", Path.GetFileName(filePath), added);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "  {FileName}: failed to insert missing keys", Path.GetFileName(filePath));
                skipped++;
            }
        }

        _logger.LogInformation(
            "refresh-keys completed: {TotalAdded} key(s) added across {Processed} file(s) ({Skipped} skipped)",
            totalAdded, processed, skipped);

        return new RefreshResult(processed, skipped, totalAdded, addedByFile);
    }

}

public sealed record RefreshResult(
    int FilesProcessed,
    int FilesSkipped,
    int TotalKeysAdded,
    IReadOnlyDictionary<string, int> AddedByFile);
