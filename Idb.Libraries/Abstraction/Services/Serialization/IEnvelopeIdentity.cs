namespace Idb.Libraries.Abstractions.Services.Serialization;

/// <summary>
/// The identity of a record in its repository. The revision is the committed write revision,
/// separate from the contract version. Neither value grants access to the record.
/// </summary>
public interface IEnvelopeIdentity
{
    /// <summary>Stable record key in this repository and authorized scope.</summary>
    string RecordId { get; }

    /// <summary>Expected write revision. Zero represents an unsaved or legacy record.</summary>
    long Revision { get; }
}
