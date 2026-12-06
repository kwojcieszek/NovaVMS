namespace NovaVMS.App.Models;

/// <summary>
/// Outcome of adding a camera to a saved view.
/// </summary>
public enum SavedViewAddResult
{
    Added,
    AlreadyInView,
    ViewFull
}
