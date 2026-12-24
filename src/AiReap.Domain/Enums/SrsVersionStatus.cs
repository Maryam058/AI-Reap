namespace AiReap.Domain.Enums;

// The processing state of a later version (V2, V3, ...) of an SRS document (RequirementSource.VersionNumber >= 2).
// Version 1 - every source uploaded the ordinary way, including every source that existed before versions -
// has no status (null): it is processed by the normal analysis and extraction pipeline, and is the baseline.
// Stored as int; values are fixed (the "one pending version per document" index filters on Uploaded and Processing).
public enum SrsVersionStatus
{
    // Stored with its text (and original file); not compared with the earlier version yet.
    Uploaded = 0,

    // Requirement extraction and comparison are running.
    Processing = 1,

    // Extraction and comparison completed; the latest Processed version is the document's current version.
    Processed = 2,

    // Extraction or comparison failed; the version is kept and can be processed again or withdrawn.
    Failed = 3,

    // Withdrawn by a person before it was processed. Kept (never deleted) for the history; its number is not reused.
    Withdrawn = 4
}
