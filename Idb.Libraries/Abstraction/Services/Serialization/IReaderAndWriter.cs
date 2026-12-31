using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes
{
    public interface IReaderAndWriter<TContract>  
        where TContract : class, IStoredContract<TContract>
    {
        IObjectReader<TContract> Reader { get; }
        IObjectWriter<TContract> Writer { get; }
    }
}
