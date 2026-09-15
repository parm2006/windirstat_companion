namespace DiskAssistant.Models;

public enum DeletionLevel
{
    NoDeletionRecommended = 0,
    OfficialCleanupOnly = 1,
    FolderContentsMayBeCleared = 2,
    SelectedItemMayBeDeleted = 3
}
