using IdempotencyEngine.Domain.Constants;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Exceptions;
using IdempotencyEngine.Domain.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IdempotencyEngine.Domain.Services;

/// <summary>
/// Implements the §5.8 3-tier lookup cascade (Exact -> Variant KNN -> Anchor ANN)
/// with a 0.20 distance threshold.
/// </summary>
public class LookupService : ILookupService
{
    private const float LookupThreshold = 0.20f;
    private static readonly HashSet<string> AllowedKinds = new(StringComparer.Ordinal) { "error", "problem", "decision" };

    private readonly IIncidentReadRepository _incidentReadRepo;
    private readonly IVariantReadRepository _variantReadRepo;
    private readonly IDomainRegistry _domainRegistry;
    private readonly ITextNormalizer _textNormalizer;
    private readonly IFingerprintGenerator _fingerprintGenerator;
    private readonly IHasher _hasher;
    private readonly IEmbeddingProvider _embeddingProvider;
    private readonly ILogger<LookupService> _logger;

    public LookupService(
        IIncidentReadRepository incidentReadRepo,
        IVariantReadRepository variantReadRepo,
        IDomainRegistry domainRegistry,
        ITextNormalizer textNormalizer,
        IFingerprintGenerator fingerprintGenerator,
        IHasher hasher,
        IEmbeddingProvider embeddingProvider,
        ILogger<LookupService>? logger = null)
    {
        _incidentReadRepo = incidentReadRepo;
        _variantReadRepo = variantReadRepo;
        _domainRegistry = domainRegistry;
        _textNormalizer = textNormalizer;
        _fingerprintGenerator = fingerprintGenerator;
        _hasher = hasher;
        _embeddingProvider = embeddingProvider;
        _logger = logger ?? NullLogger<LookupService>.Instance;
    }

    public async Task<LookupResult> LookupAsync(LookupRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Text))
        {
            throw new DomainValidationException("Lookup text cannot be null or whitespace.");
        }

        if (InputGuards.HasNul(request.Text) || InputGuards.HasNul(request.Domain) || InputGuards.HasNul(request.Kind))
        {
            throw new DomainValidationException($"Text, kind and domain {ValidationMessages.NulNotAllowed}");
        }

        var kind = !string.IsNullOrWhiteSpace(request.Kind) ? request.Kind : "error";
        if (!AllowedKinds.Contains(kind))
        {
            throw new DomainValidationException($"Invalid kind '{kind}'. Must be one of: error, problem, decision.");
        }

        var domain = !string.IsNullOrWhiteSpace(request.Domain) ? request.Domain : "default";
        if (!InputGuards.IsValidDomainName(domain))
        {
            throw new DomainValidationException(ValidationMessages.InvalidDomainName);
        }

        var domainItem = await _domainRegistry.GetDomainAsync(domain, ct).ConfigureAwait(false);
        if (domainItem == null)
        {
            var validDomains = await _incidentReadRepo.GetValidDomainsAsync(ct).ConfigureAwait(false);
            throw new UnknownDomainException(domain, validDomains);
        }

        var shapeVersion = domainItem.ShapeVersion;
        var activeModel = _embeddingProvider.ModelName;

        var shapeTemplate = _textNormalizer.Normalize(request.Text);
        var shapeHash = _hasher.ComputeSha256(shapeTemplate);

        var ctxDict = request.Context != null ? new Dictionary<string, object>(request.Context) : new Dictionary<string, object>();
        var (contextCanonical, contextFingerprint) = _fingerprintGenerator.ComputeCanonicalAndFingerprint(ctxDict);

        if (contextCanonical.Length > InputLimits.MaxContextLength)
        {
            throw new DomainValidationException(ValidationMessages.ContextTooLong);
        }

        // Tier 1: Single LEFT JOIN query resolving anchor + fingerprint variant + active solution
        var exact = await _variantReadRepo.LookupExactMatchAsync(
            kind, domain, shapeHash, shapeVersion, contextFingerprint, ct).ConfigureAwait(false);

        if (exact != null)
        {
            if (exact.VariantId.HasValue)
            {
                _logger.LogInformation(
                    "Lookup Tier 1 (Exact Match): AnchorId={AnchorId}, VariantId={VariantId}, HasSolution={HasSolution}",
                    exact.AnchorId,
                    exact.VariantId.Value,
                    exact.SolutionId.HasValue);

                return new LookupResult(
                    Found: true,
                    AnchorId: exact.AnchorId,
                    VariantId: exact.VariantId.Value,
                    SolutionId: exact.SolutionId,
                    Solution: exact.SolutionText,
                    // Non-null when this context was merged by similarity, so it is not an exact match.
                    Distance: exact.MergedDistance,
                    Verified: exact.VariantVerified || exact.SolutionVerified
                );
            }

            // Tier 2: Anchor hit, fingerprint miss -> KNN over that anchor's variants using canonical context
            _logger.LogInformation("Lookup Tier 2 (Variant KNN) for AnchorId={AnchorId}.", exact.AnchorId);
            var contextVector = await _embeddingProvider.GenerateEmbeddingAsync(contextCanonical, ct).ConfigureAwait(false);
            var knn = await _variantReadRepo.FindNearestVariantAsync(exact.AnchorId, contextVector, activeModel, ct).ConfigureAwait(false);

            if (knn != null && knn.Distance <= LookupThreshold)
            {
                var knnVariant = await _variantReadRepo.GetVariantByIdAsync(knn.VariantId, ct).ConfigureAwait(false);
                var solution = await _variantReadRepo.GetActiveSolutionByVariantIdAsync(knn.VariantId, ct).ConfigureAwait(false);

                return new LookupResult(
                    Found: true,
                    AnchorId: exact.AnchorId,
                    VariantId: knn.VariantId,
                    SolutionId: solution?.Id,
                    Solution: solution?.Text,
                    Distance: (float)knn.Distance,
                    Verified: (knnVariant?.Verified ?? false) || (solution?.Verified ?? false)
                );
            }

            // Anchor known, no variant within threshold -> found: true, variant_id: null
            return new LookupResult(
                Found: true,
                AnchorId: exact.AnchorId,
                VariantId: null,
                SolutionId: null,
                Solution: null,
                Distance: null,
                Verified: false
            );
        }

        // Tier 3: No anchor -> ANN over anchors at <= 0.20, return top variant with anchor distance
        _logger.LogInformation("Lookup Tier 3 (Anchor ANN) for Kind={Kind}, Domain={Domain}, ShapeHash={ShapeHash}", kind, domain, shapeHash);
        var errorVector = await _embeddingProvider.GenerateEmbeddingAsync(shapeTemplate, ct).ConfigureAwait(false);
        var nearestAnchorMatch = await _incidentReadRepo.FindNearestAnchorAsync(kind, errorVector, activeModel, LookupThreshold, ct).ConfigureAwait(false);

        if (nearestAnchorMatch == null)
        {
            return new LookupResult(false, null, null, null, null, null, false);
        }

        var topVariant = await _variantReadRepo.GetTopVariantForIncidentAsync(nearestAnchorMatch.Incident.Id, ct).ConfigureAwait(false);
        var topSolution = topVariant != null
            ? await _variantReadRepo.GetActiveSolutionByVariantIdAsync(topVariant.Id, ct).ConfigureAwait(false)
            : null;

        return new LookupResult(
            Found: true,
            AnchorId: nearestAnchorMatch.Incident.Id,
            VariantId: topVariant?.Id,
            SolutionId: topSolution?.Id,
            Solution: topSolution?.Text,
            Distance: (float)nearestAnchorMatch.Distance,
            Verified: (topVariant?.Verified ?? false) || (topSolution?.Verified ?? false)
        );
    }
}
