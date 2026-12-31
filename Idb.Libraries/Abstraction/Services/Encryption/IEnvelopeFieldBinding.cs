using InterfaceDB.Contracts;

namespace InterfaceDB.Security.Encryption;

/// <summary>Finalizes encrypted fields after the provider chooses the physical record identity.</summary>
public interface IEnvelopeFieldBinding<TContract> where TContract : class, IStoredContract<TContract>
{
    void BindFields(IObjectEnvelope<TContract> envelope);
}
