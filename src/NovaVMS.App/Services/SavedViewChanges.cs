using NovaVMS.App.Models;
using NovaVMS.Core.Models;

namespace NovaVMS.App.Services;

internal static class SavedViewChanges
{
    public static bool Apply(SavedCameraView view, GroupLiveView layout, int? maximizedTileIndex)
    {
        var previous = view.Layout;

        if (previous.LayoutId == layout.LayoutId && previous.LayoutCount == layout.LayoutCount
            && previous.Cameras.SequenceEqual(layout.Cameras) && previous.EmptySlots.SetEquals(layout.EmptySlots)
            && view.MaximizedTileIndex == maximizedTileIndex)
        {
            return false;
        }

        view.Layout = layout.Copy();
        view.MaximizedTileIndex = maximizedTileIndex;

        return true;
    }

    /// <summary>
    /// Places the camera on the first free tile of a view that is not open in the live view.
    /// </summary>
    public static SavedViewAddResult AddCamera(SavedCameraView view, CameraReference camera)
    {
        var layout = view.Layout;

        if (layout.Cameras.Take(layout.LayoutCount).Contains(camera))
        {
            return SavedViewAddResult.AlreadyInView;
        }

        var index = Enumerable.Range(0, layout.LayoutCount)
            .FirstOrDefault(slot => slot >= layout.Cameras.Count || layout.Cameras[slot] is null, -1);

        if (index < 0)
        {
            return SavedViewAddResult.ViewFull;
        }

        while (layout.Cameras.Count <= index)
        {
            layout.Cameras.Add(null);
        }

        layout.Cameras[index] = camera;

        layout.EmptySlots.Remove(index);

        return SavedViewAddResult.Added;
    }
}
