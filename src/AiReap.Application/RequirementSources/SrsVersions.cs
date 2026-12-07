using System.Text.RegularExpressions;
using AiReap.Application.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;

namespace AiReap.Application.RequirementSources;

// Names of the two unique indexes that keep SRS versions consistent (AiReapDbContext), so a save that loses a
// race on one of them is recognised (ArtifactPersistence.IsUniqueViolationOn).
public static class SrsVersionIndexes
{
    public const string VersionNumber = "IX_RequirementSources_DocumentGroupId_VersionNumber";
    public const string OnePending = "IX_RequirementSources_DocumentGroupId_Pending";
}

// What every part of the system needs to know about SRS versions, without a database call.
public static class SrsVersions
{
    public static readonly IReadOnlyList<SrsVersionStatus> PendingStatuses = [SrsVersionStatus.Uploaded, SrsVersionStatus.Processing];

    // The document a source belongs to: its version-1 source.
    public static Guid DocumentIdOf(RequirementSource source) => source.DocumentGroupId ?? source.Id;

    public static int VersionOf(RequirementSource source) => source.VersionNumber ?? 1;

    // V2, V3, ...: a later version of a document, processed only through the version workflow.
    public static bool IsLaterVersion(RequirementSource source) => source.DocumentGroupId is not null;

    public static bool IsPending(RequirementSource source) =>
        source.ProcessingStatus is { } status && PendingStatuses.Contains(status);

    public const string LaterVersionMessage =
        "This is a later version of an SRS document. Its requirements are compared with the existing ones " +
        "through the version workflow, so it is not analysed or generated from as a separate source - " +
        "that would duplicate the requirements and everything built on them.";

    // The guard for every whole-source AI operation (analysis, extraction, additional requirements, stories,
    // rules, quality, design, data entities, APIs, tasks, batched runs, agent runs). A later version would
    // otherwise be processed as an unrelated source: every requirement it repeats would be extracted again
    // (extraction de-duplicates per source), and every downstream artifact generated again on top.
    public static void EnsureWholeSourceProcessingAllowed(RequirementSource source)
    {
        if (IsLaterVersion(source))
        {
            throw new ConflictException(LaterVersionMessage);
        }
    }

    // Two texts are the same document when they differ only in white space.
    public static string NormalizedText(string? text) =>
        Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
}

// An upload whose file (or text) is an existing version of the same document. 409, nothing saved.
public sealed class DuplicateSrsVersionException(int existingVersion, bool sameFile)
    : ConflictException(sameFile
        ? $"This file is identical to version {existingVersion} of the document. Nothing was uploaded."
        : $"This file has the same text as version {existingVersion} of the document. Nothing was uploaded.")
{
    public int ExistingVersion { get; } = existingVersion;
    public bool SameFile { get; } = sameFile;
}
