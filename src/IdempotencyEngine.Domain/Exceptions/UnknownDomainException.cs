namespace IdempotencyEngine.Domain.Exceptions;

/// <summary>
/// Exception thrown when a request specifies a domain that does not exist in the Domains registry.
/// </summary>
public class UnknownDomainException : Exception
{
    public string Domain { get; }
    public IReadOnlyList<string> ValidDomains { get; }

    public UnknownDomainException(string domain, IReadOnlyList<string> validDomains)
        : base($"Unknown domain '{domain}'. Valid domains: {(validDomains.Count > 0 ? string.Join(", ", validDomains) : "(none)")}")
    {
        Domain = domain;
        ValidDomains = validDomains;
    }
}
