namespace InterfaceDB.Engine.Revisions;

public static class RevisionRules
{
    public static bool Matches(bool isInsert, long? current, long expected)
        => isInsert ? current is null && expected == 0 : current.HasValue && current.Value == expected;
}
