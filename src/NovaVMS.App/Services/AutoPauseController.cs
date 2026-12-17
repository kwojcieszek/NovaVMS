using NovaVMS.Core.Models;

namespace NovaVMS.App.Services;

internal sealed class AutoPauseController
{
    /// <summary>
    /// Mouse travel (logical pixels) within one idle timer tick needed to resume, so a bumped desk or a jittery mouse does not.
    /// </summary>
    public const double MouseResumeDistance = 200;

    private bool _resumeRequested;
    private double _mouseDistance;

    public void ResumeHandled()
    {
        _resumeRequested = false;
        _mouseDistance = 0;
    }

    public AutoPauseAction OnActivity(AppSettings settings, double mouseDistance, bool keyPressed)
    {
        if (settings.ResumeOnMouseMove)
        {
            _mouseDistance += mouseDistance;
        }

        _resumeRequested |= _mouseDistance >= MouseResumeDistance
            || (keyPressed && settings.ResumeOnKeyDown);

        return _resumeRequested ? AutoPauseAction.Resume : AutoPauseAction.None;
    }

    public AutoPauseAction OnTick(AppSettings settings, TimeSpan elapsed)
    {
        // Only movement made within one tick counts towards the resume distance.
        _mouseDistance = 0;

        if (settings.AutoPauseMinutes > 0 && elapsed >= TimeSpan.FromMinutes(settings.AutoPauseMinutes))
        {
            _resumeRequested = false;

            return AutoPauseAction.Pause;
        }

        // Retry an allowed resume while the players finish pausing.
        return _resumeRequested ? AutoPauseAction.Resume : AutoPauseAction.None;
    }
}
