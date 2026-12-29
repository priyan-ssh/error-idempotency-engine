using System;
using Xunit;
using FluentAssertions;
using IdempotencyEngine.Domain.Constants;
using IdempotencyEngine.Domain.Services;

namespace IdempotencyEngine.Tests.Services;

public class TextNormalizerTests
{
    [Fact]
    public void Normalize_WithNullOrWhitespaceText_ThrowsArgumentException()
    {
        // Arrange

        // Act
        Action act = () => new TextNormalizer().Normalize("");
        // Assert
        act.Should().Throw<ArgumentException>()
            .WithMessage($"{ValidationMessages.TextCannotBeNullOrWhitespace}*");
    }

    [Fact]
    public void Normalize_ShouldLowercaseAndTrimWhitespace()
    {
        // Arrange
        string input = "   Hello World!   ";
        // Act
        string result = new TextNormalizer().Normalize(input);
        // Assert
        result.Should().Be("hello world!");
    }

    [Fact]
    public void Normalize_ShouldReplaceTimestampsWithPlaceholder()
    {
        // Arrange
        string input = "2023-10-01T12:00:00Z";
        // Act
        string result = new TextNormalizer().Normalize(input);
        // Assert
        result.Should().Be("<TIMESTAMP>");
    }

    [Fact]
    public void Normalize_ShouldReplaceIPAddressesWithPlaceholder()
    {
        // Arrange
        string input = "User connected from 192.168.1.1";
        // Act
        string result = new TextNormalizer().Normalize(input);
        // Assert
        result.Should().Be("user connected from <IP_ADDRESS>");
    }

    [Fact]
    public void Normalize_ShouldReplaceUUIDsWithPlaceholder()
    {
        // Arrange
        string input = "User ID: 123e4567-e89b-12d3-a456-426614174000";
        // Act
        string result = new TextNormalizer().Normalize(input);
        // Assert
        result.Should().Be("user id: <UUID>");
    }

    [Fact]
    public void Normalize_ShouldReplaceProcessIdsAndNumbersWithPlaceholder()
    {
        // Arrange
        string input = "Process ID: 12345";
        // Act
        string result = new TextNormalizer().Normalize(input);
        // Assert
        result.Should().Be("process id: <PROCESS_ID>");
    }

    [Fact]
    public void Normalize_ShouldReplaceMemoryAddressesWithPlaceholder()
    {
        // Arrange
        string input = "Memory address: 0x7ffdfc3a";
        // Act
        string result = new TextNormalizer().Normalize(input);
        // Assert
        result.Should().Be("memory address: <MEMORY_ADDRESS>");
    }

    [Fact]
    public void ComputeShapeHash_Returns64CharLowercaseHex()
    {
        // Arrange
        var normalizer = new TextNormalizer(new Sha256Hasher());
        string normalized = normalizer.Normalize("user connected from 192.168.1.1");

        // Act
        string hash = normalizer.ComputeShapeHash(normalized);

        // Assert
        hash.Should().HaveLength(64);
        hash.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Theory]
    [InlineData("process exited with exit code 1", "process exited with exit code 137", false)]
    [InlineData("upstream returned HTTP 404", "upstream returned HTTP 500", false)]
    [InlineData("Python 3.11 module error", "Python 2.7 module error", false)]
    [InlineData("PM: hibernation failed: I/O error, dev /dev/sda, sector 12345", "PM: hibernation failed: I/O error, dev /dev/sdb, sector 99999", true)]
    [InlineData("failed opening /tmp/tmpk3j2h1/lock", "failed opening /tmp/tmpx9z0a2/lock", true)]
    [InlineData("permission denied at /home/alice/.ssh/config", "permission denied at /home/bob/.ssh/config", true)]
    [InlineData("fatal error at commit a1b2c3d", "fatal error at commit 9f8e7d6", true)]
    [InlineData("errno 111 on port 5432", "errno 111 on port 5433", false)]
    public void Normalize_M3Examples_BehaveAsSpecified(string inputA, string inputB, bool shouldMatch)
    {
        var normalizer = new TextNormalizer();
        var normA = normalizer.Normalize(inputA);
        var normB = normalizer.Normalize(inputB);

        if (shouldMatch)
        {
            normA.Should().Be(normB);
        }
        else
        {
            normA.Should().NotBe(normB);
        }
    }

    [Fact]
    public void RulesHash_IsDeterministic64CharHex()
    {
        var n1 = new TextNormalizer();
        var n2 = new TextNormalizer();

        n1.RulesHash.Should().HaveLength(64);
        n1.RulesHash.Should().Be(n2.RulesHash);
    }
}
