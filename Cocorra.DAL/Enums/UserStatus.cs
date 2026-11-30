namespace Cocorra.DAL.Enums
{
    public enum UserStatus
    {
        Pending,
        Active,
        Rejected,
        Banned,
        ReRecord,
        // Anonymized tombstone kept so chats, reports and audit rows still resolve; never a login state.
        Deleted
    }
}