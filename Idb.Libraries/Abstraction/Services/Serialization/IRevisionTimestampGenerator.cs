namespace InterfaceDB.Engine.Revisions;

public interface IRevisionTimestampGenerator
{
    long Next(long observedRevisionTimestampUtcMicroseconds);
}
