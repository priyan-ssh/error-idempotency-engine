using IdempotencyEngine.Domain.Constants;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Entities;
using IdempotencyEngine.Domain.Exceptions;
using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Domain.Models;
using IdempotencyEngine.Domain.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IdempotencyEngine.Domain.Services;

/// <summary>
/// Implements the core ingestion domain service orchestration covering Cases A, B, and C,
/// peek-before-embed, idempotency gating, deterministic sample ordering, advisory locking,
/// canonical context embedding, fingerprint-to-variant mapping, and per-sample outcomes.
/// </summary>
public class IngestionService : IIngestionService
{
    private static readonly HashSet<string> AllowedKinds = new(StringComparer.Ordinal) { "error", "problem", "decision" };
    private static readonly HashSet<string> AllowedOrigins = new(StringComparer.Ordinal) { "watcher", "agent", "human", "dashboard" };

    private readonly IIncidentReadRepository _incidentReadRepo;
    private readonly IVariantReadRepository _variantReadRepo;
    private readonly IDomainRegistry _domainRegistry;
    private readonly ITransactionHelper _transactionHelper;
    private readonly ITextNormalizer _textNormalizer;
    private readonly IFingerprintGenerator _fingerprintGenerator;
    private readonly IHasher _hasher;
    private readonly IEmbeddingProvider _embeddingProvider;
    private readonly ILogger<IngestionService> _logger;
    private readonly IngestionOptions _options;

    public IngestionService(
        IIncidentReadRepository incidentReadRepo,
        IVariantReadRepository variantReadRepo,
        IDomainRegistry domainRegistry,
        ITransactionHelper transactionHelper,
        ITextNormalizer textNormalizer,
        IFingerprintGenerator fingerprintGenerator,
        IHasher hasher,
        IEmbeddingProvider embeddingProvider,
        ILogger<IngestionService>? logger = null,
        IOptions<IngestionOptions>? options = null)
    {
        _incidentReadRepo = incidentReadRepo;
        _variantReadRepo = variantReadRepo;
        _domainRegistry = domainRegistry;
        _transactionHelper = transactionHelper;
        _textNormalizer = textNormalizer;
        _fingerprintGenerator = fingerprintGenerator;
        _hasher = hasher;
        _embeddingProvider = embeddingProvider;
        _logger = logger ?? NullLogger<IngestionService>.Instance;
        _options = options?.Value ?? new IngestionOptions();
    }

    public async Task<IngestResult> IngestBatchAsync(IngestBatchRequest request, CancellationToken ct = default)
    {
        ValidateRequest(request);

        var kind = request.Kind!;
        var domain = request.Domain!;
        var origin = request.Origin!;
        var batchId = !string.IsNullOrWhiteSpace(request.BatchId) ? request.BatchId : Guid.NewGuid().ToString("N");

        var domainItem = await _domainRegistry.GetDomainAsync(domain, ct).ConfigureAwait(false);
        if (domainItem == null)
        {
            var validDomains = await _incidentReadRepo.GetValidDomainsAsync(ct).ConfigureAwait(false);
            throw new UnknownDomainException(domain, validDomains);
        }

        var shapeVersion = domainItem.ShapeVersion;
        if (!string.IsNullOrWhiteSpace(request.ShapeVersion) &&
            !string.Equals(request.ShapeVersion, shapeVersion, StringComparison.Ordinal))
        {
            _logger.LogInformation(
                "Client shape_version '{ClientShapeVersion}' differs from domain '{Domain}' shape_version '{DomainShapeVersion}'; using domain version.",
                request.ShapeVersion,
                domain,
                shapeVersion);
        }

        if (!string.IsNullOrWhiteSpace(request.RulesHash) &&
            !string.Equals(request.RulesHash, _textNormalizer.RulesHash, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Rules hash drift detected for Domain={Domain}: client={ClientRulesHash}, server={ServerRulesHash}. Server rules win.",
                domain,
                request.RulesHash,
                _textNormalizer.RulesHash);
        }

        _logger.LogInformation("Processing Ingestion Batch [BatchId: {BatchId}] with {SampleCount} samples.", batchId, request.Samples.Count);

        var compositeGroups = new Dictionary<string, (string ShapeTemplate, string ShapeHash, List<(int Index, IngestSample Sample, string ContextCanonical, string ContextFingerprint)> Samples)>(StringComparer.Ordinal);

        // Every remaining input check happens here, before any write; all bad samples are reported together.
        var contextErrors = new List<string>();
        long batchChars = 0;
        for (int i = 0; i < request.Samples.Count; i++)
        {
            var sample = request.Samples[i];
            var shapeTemplate = _textNormalizer.Normalize(sample.RawText);
            var shapeHash = _hasher.ComputeSha256(shapeTemplate);
            var groupKey = $"{kind}:{domain}:{shapeHash}:{shapeVersion}";

            var ctxDict = sample.Context != null ? new Dictionary<string, object>(sample.Context) : new Dictionary<string, object>();
            string contextCanonical, contextFingerprint;
            try
            {
                (contextCanonical, contextFingerprint) = _fingerprintGenerator.ComputeCanonicalAndFingerprint(ctxDict);
            }
            catch (DomainValidationException ex)
            {
                contextErrors.Add($"Sample[{i}]: {ex.Message}");
                continue;
            }

            if (contextCanonical.Length > InputLimits.MaxContextLength)
            {
                contextErrors.Add($"Sample[{i}]: {ValidationMessages.ContextTooLong}");
                continue;
            }

            batchChars += sample.RawText.Length + contextCanonical.Length;
            if (batchChars > InputLimits.MaxBatchChars)
            {
                contextErrors.Add(ValidationMessages.BatchTooLarge);
                break;
            }

            if (!compositeGroups.TryGetValue(groupKey, out var group))
            {
                group = (shapeTemplate, shapeHash, new List<(int, IngestSample, string, string)>());
                compositeGroups[groupKey] = group;
            }
            group.Samples.Add((i, sample, contextCanonical, contextFingerprint));
        }

        if (contextErrors.Count > 0)
        {
            throw new DomainValidationException(contextErrors);
        }

        Guid? lastResolvedAnchorId = null;
        int totalProcessedCount = 0;
        var orderedSampleResults = new IngestSampleResult[request.Samples.Count];

        // Each shape group commits on its own, in a fixed order (Rule 02). A failure in one group is reported
        // on that group's samples and the next group still runs, so the client knows exactly what to resend.
        foreach (var (groupKey, group) in compositeGroups.OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            try
            {
                var groupResult = await IngestGroupAsync(kind, domain, origin, shapeVersion, groupKey, group.ShapeTemplate, group.ShapeHash, group.Samples, ct).ConfigureAwait(false);
                foreach (var (origIdx, res) in groupResult.Results)
                {
                    orderedSampleResults[origIdx] = res;
                }

                lastResolvedAnchorId = groupResult.AnchorId ?? lastResolvedAnchorId;
                totalProcessedCount += groupResult.ProcessedCount;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                var (retryable, reason) = ClassifyGroupFailure(ex);
                if (retryable)
                {
                    _logger.LogWarning(ex, "Group {GroupKey} failed ({Reason}); {Count} samples reported as retryable.", groupKey, reason, group.Samples.Count);
                }
                else
                {
                    _logger.LogError(ex, "Group {GroupKey} failed ({Reason}); {Count} samples reported as failed.", groupKey, reason, group.Samples.Count);
                }

                foreach (var p in group.Samples)
                {
                    orderedSampleResults[p.Index] = new IngestSampleResult(
                        p.Sample.EventId, null, null, IngestFailureReasons.FailedOutcome, retryable, reason);
                }
            }
        }

        var failedCount = orderedSampleResults.Count(r => r.Outcome == IngestFailureReasons.FailedOutcome);
        return new IngestResult(
            failedCount == 0,
            lastResolvedAnchorId,
            totalProcessedCount,
            orderedSampleResults,
            StoredCount: orderedSampleResults.Length - failedCount,
            FailedCount: failedCount);
    }

    private async Task<(Guid? AnchorId, int ProcessedCount, IReadOnlyList<(int OriginalIndex, IngestSampleResult Result)> Results)> IngestGroupAsync(
        string kind,
        string domain,
        string origin,
        string shapeVersion,
        string groupKey,
        string batchShapeTemplate,
        string shapeHash,
        List<(int Index, IngestSample Sample, string ContextCanonical, string ContextFingerprint)> batchSamples,
        CancellationToken ct)
    {
        var anchor = await _incidentReadRepo.GetIncidentByShapeAsync(kind, domain, shapeHash, shapeVersion, ct).ConfigureAwait(false);
        var anchorExists = anchor != null;

        IReadOnlyDictionary<string, Guid> existingByFp = anchorExists
            ? await _variantReadRepo.GetVariantIdsByFingerprintsAsync(
                anchor!.Id,
                batchSamples.Select(p => p.ContextFingerprint),
                ct).ConfigureAwait(false)
            : new Dictionary<string, Guid>(StringComparer.Ordinal);

        var preparedSamples = batchSamples
            .Select(p => new PreparedSampleItem(
                p.Index,
                p.Sample,
                p.ContextFingerprint,
                p.ContextCanonical,
                existingByFp.TryGetValue(p.ContextFingerprint, out var vId) ? vId : null))
            .OrderBy(s => s.ContextFingerprint, StringComparer.Ordinal)
            .ToList();

        bool allVariantsHit = anchorExists && preparedSamples.All(s => s.ExistingVariantId.HasValue);
        float[]? errorEmbedding = null;
        var missingContextEmbeddings = new Dictionary<string, float[]>(StringComparer.Ordinal);

        if (!allVariantsHit)
        {
            if (!anchorExists)
            {
                _logger.LogInformation("Case C: Anchor missing for Kind={Kind}, Domain={Domain}, ShapeHash={ShapeHash}. Computing embeddings.", kind, domain, shapeHash);
            }
            else
            {
                _logger.LogInformation("Case B: Anchor exists for Kind={Kind}, Domain={Domain}, ShapeHash={ShapeHash}, but some variants missed. Computing missing context embeddings.", kind, domain, shapeHash);
            }

            (errorEmbedding, missingContextEmbeddings) = await ResolveMissingEmbeddingsAsync(
                anchorExists, batchShapeTemplate, preparedSamples, ct
            ).ConfigureAwait(false);
        }
        else
        {
            _logger.LogDebug("Case A: All fingerprints hit for Group={GroupKey}. Zero embedding calls required.", groupKey);
        }

        Guid? resolvedAnchorId = null;
        bool isNewAnchor = false;
        int processedCount = 0;
        IReadOnlyList<(int OriginalIndex, IngestSampleResult Result)> groupSampleResults = Array.Empty<(int, IngestSampleResult)>();

        if (allVariantsHit)
        {
            var zeroLockParams = new ZeroLockUpdateIngestionParameters(anchor!.Id, preparedSamples);
            var caseAResult = await _transactionHelper.ExecuteInTransactionAsync(
                ctx => UpdateExistingIncidentsOnAllVariantsHitAsync(ctx, zeroLockParams, ct),
                ct
            ).ConfigureAwait(false);

            resolvedAnchorId = caseAResult.AnchorId;
            processedCount = caseAResult.ProcessedCount;
            groupSampleResults = caseAResult.Results;
        }
        else
        {
            var lockKey = AdvisoryLockKey.Format(kind, domain, shapeHash, shapeVersion);
            var budgetMs = _options.LockBudgetMs > 0 ? _options.LockBudgetMs : 2000;
            var deadline = DateTime.UtcNow.AddMilliseconds(budgetMs);
            bool acquired = false;

            var lockedParams = new LockedIngestionParameters(
                anchor?.Id,
                kind, domain, shapeHash, shapeVersion, batchShapeTemplate,
                origin, errorEmbedding, preparedSamples, missingContextEmbeddings
            );

            while (DateTime.UtcNow < deadline && !acquired)
            {
                acquired = await _transactionHelper.ExecuteInTransactionAsync(
                    async ctx =>
                    {
                        var lockAcquired = await ctx.TryAcquireAdvisoryXactLockAsync(lockKey, ct).ConfigureAwait(false);
                        if (!lockAcquired)
                        {
                            return false;
                        }

                        var lockedResult = await RegisterNewVariantsUnderLockAsync(
                            ctx, lockedParams, ct
                        ).ConfigureAwait(false);

                        resolvedAnchorId = lockedResult.AnchorId;
                        isNewAnchor = lockedResult.IsNewAnchor;
                        processedCount = lockedResult.ProcessedCount;
                        groupSampleResults = lockedResult.Results;
                        return true;
                    },
                    ct
                ).ConfigureAwait(false);

                if (acquired || DateTime.UtcNow >= deadline)
                {
                    break;
                }

                var baseInterval = _options.LockRetryIntervalMs > 0 ? _options.LockRetryIntervalMs : 50;
                var maxJitter = _options.LockRetryJitterMs >= 0 ? _options.LockRetryJitterMs : 25;
                var jitter = maxJitter > 0 ? Random.Shared.Next(0, maxJitter + 1) : 0;
                await Task.Delay(baseInterval + jitter, ct).ConfigureAwait(false);
            }

            if (!acquired)
            {
                _logger.LogWarning("Advisory lock acquisition timed out after {BudgetMs}ms for key {LockKey}", budgetMs, lockKey);
                throw new AdvisoryLockTimeoutException(lockKey, 1);
            }
        }

        return (resolvedAnchorId, processedCount, groupSampleResults);
    }

    /// <summary>
    /// Sorts a group failure into retryable (lock busy, transient database error) or not (anything else).
    /// Uses DbException.IsTransient so the domain layer needs no reference to a database driver.
    /// </summary>
    internal static (bool Retryable, string Reason) ClassifyGroupFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case AdvisoryLockTimeoutException:
                    return (true, IngestFailureReasons.LockTimeout);
                case System.Data.Common.DbException { IsTransient: true }:
                case TimeoutException:
                case OperationCanceledException:
                    return (true, IngestFailureReasons.DatabaseUnavailable);
            }
        }

        return (false, IngestFailureReasons.InternalError);
    }

    private static void ValidateRequest(IngestBatchRequest? request)
    {
        if (request is null)
        {
            throw new DomainValidationException("Request body cannot be null.");
        }

        var errors = new List<string>();

        // Client tags are only compared and logged, but they must be bounded and free of control characters.
        foreach (var (name, value, max) in new[]
        {
            ("BatchId", request.BatchId, InputLimits.MaxClientTagLength),
            ("RulesHash", request.RulesHash, InputLimits.MaxClientTagLength),
            ("ShapeVersion", request.ShapeVersion, InputLimits.MaxShapeVersionLength),
        })
        {
            if (value is not null && (value.Length > max || InputGuards.HasControlChars(value)))
            {
                errors.Add($"{name} must be at most {max} characters with no control characters.");
            }
        }

        if (string.IsNullOrWhiteSpace(request.Kind))
        {
            errors.Add(ValidationMessages.KindIsRequired);
        }
        else if (!AllowedKinds.Contains(request.Kind))
        {
            errors.Add(ValidationMessages.InvalidKind);
        }

        if (string.IsNullOrWhiteSpace(request.Domain))
        {
            errors.Add(ValidationMessages.DomainIsRequired);
        }
        else if (!InputGuards.IsValidDomainName(request.Domain))
        {
            errors.Add(ValidationMessages.InvalidDomainName);
        }

        if (string.IsNullOrWhiteSpace(request.Origin))
        {
            errors.Add(ValidationMessages.OriginIsRequired);
        }
        else if (!AllowedOrigins.Contains(request.Origin))
        {
            errors.Add(ValidationMessages.InvalidOrigin);
        }

        if (request.Samples is null)
        {
            errors.Add(ValidationMessages.SamplesCollectionCannotBeNull);
        }
        else if (request.Samples.Count == 0)
        {
            errors.Add(ValidationMessages.AtLeastOneSampleRequired);
        }
        else if (request.Samples.Count > 500)
        {
            errors.Add(ValidationMessages.TooManySamples);
        }
        else
        {
            for (int i = 0; i < request.Samples.Count; i++)
            {
                var sample = request.Samples[i];
                if (sample is null)
                {
                    errors.Add($"Sample[{i}] cannot be null.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(sample.EventId))
                {
                    errors.Add($"Sample[{i}]: {ValidationMessages.EventIdIsRequired}");
                }
                else if (sample.EventId.Length > InputLimits.MaxEventIdLength)
                {
                    errors.Add($"Sample[{i}]: {ValidationMessages.EventIdTooLong}");
                }
                else if (InputGuards.HasNul(sample.EventId))
                {
                    errors.Add($"Sample[{i}]: EventId {ValidationMessages.NulNotAllowed}");
                }

                if (string.IsNullOrWhiteSpace(sample.RawText))
                {
                    errors.Add($"Sample[{i}]: {ValidationMessages.RawTextIsRequired}");
                }
                else if (sample.RawText.Length > 8192)
                {
                    errors.Add($"Sample[{i}]: {ValidationMessages.RawTextLengthExceeded}");
                }
                else if (InputGuards.HasNul(sample.RawText))
                {
                    errors.Add($"Sample[{i}]: RawText {ValidationMessages.NulNotAllowed}");
                }

                if (sample.CollapsedCount < 1 || sample.CollapsedCount > InputLimits.MaxCollapsedCount)
                {
                    errors.Add($"Sample[{i}]: {ValidationMessages.CollapsedCountOutOfRange}");
                }
            }
        }

        if (errors.Count == 0 && request.Samples!.Sum(s => (long)s.RawText.Length) > InputLimits.MaxBatchChars)
        {
            errors.Add(ValidationMessages.BatchTooLarge);
        }

        if (errors.Count > 0)
        {
            throw new DomainValidationException(errors);
        }
    }

    private async Task<(Guid AnchorId, int ProcessedCount, List<(int OriginalIndex, IngestSampleResult Result)> Results)> UpdateExistingIncidentsOnAllVariantsHitAsync(
        IIngestionTransactionContext ctx,
        ZeroLockUpdateIngestionParameters parameters,
        CancellationToken ct)
    {
        int processedCount = 0;
        var results = new List<(int, IngestSampleResult)>(parameters.PreparedSamples.Count);

        foreach (var s in parameters.PreparedSamples)
        {
            var variantId = s.ExistingVariantId!.Value;
            var claimedEventId = await ctx.TryClaimIngestEventAsync(s.Sample.EventId, ct).ConfigureAwait(false);
            if (claimedEventId == null)
            {
                results.Add((s.OriginalIndex, new IngestSampleResult(s.Sample.EventId, parameters.AnchorId, variantId, "duplicate")));
                continue;
            }

            await ctx.IncrementVariantOccurrenceCountAsync(
                variantId, s.Sample.CollapsedCount, false, ct
            ).ConfigureAwait(false);
            processedCount++;
            results.Add((s.OriginalIndex, new IngestSampleResult(s.Sample.EventId, parameters.AnchorId, variantId, "hit")));
        }

        return (parameters.AnchorId, processedCount, results);
    }

    private async Task<(Guid? AnchorId, bool IsNewAnchor, int ProcessedCount, List<(int OriginalIndex, IngestSampleResult Result)> Results)> RegisterNewVariantsUnderLockAsync(
        IIngestionTransactionContext ctx,
        LockedIngestionParameters parameters,
        CancellationToken ct)
    {
        Guid innerAnchorId;
        bool newAnchorCreated = false;
        int processedCount = 0;
        var results = new List<(int, IngestSampleResult)>(parameters.PreparedSamples.Count);

        // Claim event ids before creating anything, so a batch of replays leaves no empty anchor behind.
        var claimed = new bool[parameters.PreparedSamples.Count];
        for (int i = 0; i < claimed.Length; i++)
        {
            claimed[i] = await ctx.TryClaimIngestEventAsync(parameters.PreparedSamples[i].Sample.EventId, ct).ConfigureAwait(false) != null;
        }

        if (!parameters.KnownAnchorId.HasValue && !claimed.Contains(true))
        {
            var existing = await _incidentReadRepo.GetIncidentByShapeAsync(
                parameters.Kind, parameters.Domain, parameters.ShapeHash, parameters.ShapeVersion, ct).ConfigureAwait(false);

            foreach (var s in parameters.PreparedSamples)
            {
                var variantId = existing is null
                    ? null
                    : await ctx.RecheckVariantByFingerprintAsync(existing.Id, s.ContextFingerprint, ct).ConfigureAwait(false);
                results.Add((s.OriginalIndex, new IngestSampleResult(s.Sample.EventId, existing?.Id, variantId, "duplicate")));
            }

            return (existing?.Id, false, 0, results);
        }

        if (!parameters.KnownAnchorId.HasValue)
        {
            var errorEmbedding = parameters.ErrorEmbedding ?? await _embeddingProvider.GenerateEmbeddingAsync(parameters.ShapeTemplate, ct).ConfigureAwait(false);

            var newIncident = new ProcessedIncident(
                Id: Guid.NewGuid(),
                Kind: parameters.Kind,
                Domain: parameters.Domain,
                ShapeHash: parameters.ShapeHash,
                ShapeVersion: parameters.ShapeVersion,
                ShapeTemplate: parameters.ShapeTemplate,
                Origin: parameters.Origin,
                ErrorEmbedding: errorEmbedding,
                EmbeddingModel: _embeddingProvider.ModelName,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow
            );

            var anchorRes = await ctx.InsertAnchorIfNotExistsAsync(newIncident, ct).ConfigureAwait(false);
            innerAnchorId = anchorRes.Id;
            newAnchorCreated = anchorRes.IsNew;
            if (newAnchorCreated)
            {
                await ctx.NotifyAnchorCreatedAsync(innerAnchorId, ct).ConfigureAwait(false);
            }
        }
        else
        {
            innerAnchorId = parameters.KnownAnchorId.Value;
        }

        for (int i = 0; i < parameters.PreparedSamples.Count; i++)
        {
            var s = parameters.PreparedSamples[i];
            if (!claimed[i])
            {
                var dupVariantId = s.ExistingVariantId
                    ?? await ctx.RecheckVariantByFingerprintAsync(innerAnchorId, s.ContextFingerprint, ct).ConfigureAwait(false);
                results.Add((s.OriginalIndex, new IngestSampleResult(s.Sample.EventId, innerAnchorId, dupVariantId, "duplicate")));
                continue;
            }

            var variantId = await ctx.RecheckVariantByFingerprintAsync(innerAnchorId, s.ContextFingerprint, ct).ConfigureAwait(false);
            if (variantId.HasValue)
            {
                await ctx.IncrementVariantOccurrenceCountAsync(
                    variantId.Value, s.Sample.CollapsedCount, false, ct
                ).ConfigureAwait(false);
                results.Add((s.OriginalIndex, new IngestSampleResult(s.Sample.EventId, innerAnchorId, variantId.Value, "hit")));
            }
            else
            {
                var contextEmb = parameters.MissingContextEmbeddings.TryGetValue(s.ContextCanonical, out var emb)
                    ? emb
                    : await _embeddingProvider.GenerateEmbeddingAsync(s.ContextCanonical, ct).ConfigureAwait(false);

                var knn = await ctx.FindNearestVariantKnnAsync(innerAnchorId, contextEmb, _embeddingProvider.ModelName, ct).ConfigureAwait(false);

                if (_options.AutoMergeVariants && knn != null && knn.Distance < _options.KnnMatchThreshold)
                {
                    await ctx.IncrementVariantOccurrenceCountAsync(
                        knn.VariantId, s.Sample.CollapsedCount, true, ct
                    ).ConfigureAwait(false);
                    await ctx.InsertVariantFingerprintAsync(
                        innerAnchorId, s.ContextFingerprint, knn.VariantId, merged: true, distance: knn.Distance, ct
                    ).ConfigureAwait(false);
                    results.Add((s.OriginalIndex, new IngestSampleResult(s.Sample.EventId, innerAnchorId, knn.VariantId, "merged")));
                }
                else
                {
                    bool needsReview = knn != null && knn.Distance < _options.KnnReviewThreshold;
                    string status = needsReview ? "needs_review" : "active";
                    var newVariantId = Guid.NewGuid();
                    var newVariant = new IncidentVariant(
                        Id: newVariantId,
                        IncidentId: innerAnchorId,
                        ContextFingerprint: s.ContextFingerprint,
                        ContextEmbedding: contextEmb,
                        EmbeddingModel: _embeddingProvider.ModelName,
                        ContextJson: s.ContextCanonical,
                        ContextSample: s.ContextCanonical,
                        Status: status,
                        Verified: false,
                        MergedByEmbedding: false,
                        OccurrenceCount: s.Sample.CollapsedCount,
                        Version: 1,
                        FirstSeenAt: DateTimeOffset.UtcNow,
                        LastSeenAt: DateTimeOffset.UtcNow
                    );

                    await ctx.InsertVariantAsync(newVariant, ct).ConfigureAwait(false);
                    await ctx.InsertVariantFingerprintAsync(
                        innerAnchorId, s.ContextFingerprint, newVariantId, merged: false, distance: null, ct
                    ).ConfigureAwait(false);
                    results.Add((s.OriginalIndex, new IngestSampleResult(s.Sample.EventId, innerAnchorId, newVariantId, needsReview ? "needs_review" : "new")));
                }
            }
            processedCount++;
        }

        return (innerAnchorId, newAnchorCreated, processedCount, results);
    }

    private async Task<(float[]? ErrorEmbedding, Dictionary<string, float[]> MissingContextEmbeddings)> ResolveMissingEmbeddingsAsync(
        bool anchorExists,
        string batchShapeTemplate,
        List<PreparedSampleItem> preparedSamples,
        CancellationToken ct)
    {
        var textsToEmbed = new List<string>();
        int? shapeEmbeddingIndex = null;

        if (!anchorExists)
        {
            shapeEmbeddingIndex = textsToEmbed.Count;
            textsToEmbed.Add(batchShapeTemplate);
        }

        var distinctCanonicals = new List<string>();
        var seenCanonicals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in preparedSamples.Where(s => !s.ExistingVariantId.HasValue))
        {
            if (seenCanonicals.Add(s.ContextCanonical))
            {
                distinctCanonicals.Add(s.ContextCanonical);
            }
        }

        textsToEmbed.AddRange(distinctCanonicals);

        float[]? errorEmbedding = null;
        var missingContextEmbeddings = new Dictionary<string, float[]>(StringComparer.Ordinal);

        if (textsToEmbed.Count > 0)
        {
            var batchEmbeddings = (await _embeddingProvider.GenerateBatchEmbeddingsAsync(textsToEmbed, ct).ConfigureAwait(false)).ToArray();

            if (shapeEmbeddingIndex.HasValue)
            {
                errorEmbedding = batchEmbeddings[shapeEmbeddingIndex.Value];
            }

            int embedIdx = shapeEmbeddingIndex.HasValue ? 1 : 0;
            for (int i = 0; i < distinctCanonicals.Count; i++)
            {
                missingContextEmbeddings[distinctCanonicals[i]] = batchEmbeddings[embedIdx + i];
            }
        }

        return (errorEmbedding, missingContextEmbeddings);
    }

    internal sealed record PreparedSampleItem(
        int OriginalIndex,
        IngestSample Sample,
        string ContextFingerprint,
        string ContextCanonical,
        Guid? ExistingVariantId
    );

    internal sealed record ZeroLockUpdateIngestionParameters(
        Guid AnchorId,
        IReadOnlyList<PreparedSampleItem> PreparedSamples
    );

    internal sealed record LockedIngestionParameters(
        Guid? KnownAnchorId,
        string Kind,
        string Domain,
        string ShapeHash,
        string ShapeVersion,
        string ShapeTemplate,
        string Origin,
        float[]? ErrorEmbedding,
        IReadOnlyList<PreparedSampleItem> PreparedSamples,
        IReadOnlyDictionary<string, float[]> MissingContextEmbeddings
    );
}
