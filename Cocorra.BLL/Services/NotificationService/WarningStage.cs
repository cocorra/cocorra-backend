namespace Cocorra.BLL.Services.NotificationService
{
    /// <summary>Picks the wording of an admin warning. It carries no penalty of its own.</summary>
    public enum WarningStage
    {
        /// <summary>A first warning that is not about something said in a room.</summary>
        General,
        FirstInRoom,
        Final
    }
}
