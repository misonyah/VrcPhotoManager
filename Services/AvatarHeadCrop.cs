using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services;

/// <summary>
/// Turns a detected face box into the head crop the avatar classifier is actually good at.
///
/// The classifier's training images are Booth listing art - a character filling the frame,
/// against a plain or promotional backdrop. A VRChat screenshot is the opposite: the median
/// tagged face covers 1.4% of the frame, the rest being world. Handing the whole screenshot to
/// a model trained on that art asks it to classify mostly scenery, and it behaves accordingly.
///
/// Measured over 305 photos carrying a confirmed face tag for a person known to have worn a
/// single avatar base throughout:
///
///   whole screenshot   0/305   (what this replaced)
///   head crop         29/305
///   bust crop          7/305
///   full-body crop     3/305
///
/// Tighter beats looser, which is why this is a head crop rather than an attempt to frame the
/// whole avatar: hair, ears and headwear are what separate one base from another, and every
/// extra pixel of world is noise. The absolute numbers stay low for a separate reason - the
/// negative "unknown-manual" class holds 71% of the training set - so treat them as a
/// comparison between crops, not as the classifier's ceiling.
/// </summary>
public static class AvatarHeadCrop
{
    /// <summary>How far the face box is grown about its own centre. See the class doc for the
    /// measurement behind this value; widening it made accuracy worse, not better.</summary>
    private const float Scale = 2.2f;

    /// <summary>Returned as a BodyBox so a head crop flows through the same region-scoped
    /// AvatarTypeService.Classify overload - and the same multi-subject AvatarRegion path - that
    /// AvatarBodyDetectionService's own boxes already do. Only the left/top edges are clamped;
    /// AvatarTypeService.Preprocess clamps the far edges against the decoded image itself.</summary>
    public static BodyBox For(DetectedFace face)
    {
        float centerX = face.X + face.Width / 2f;
        float centerY = face.Y + face.Height / 2f;
        float width = face.Width * Scale;
        float height = face.Height * Scale;
        int left = Math.Max(0, (int)(centerX - width / 2f));
        int top = Math.Max(0, (int)(centerY - height / 2f));
        return new BodyBox(left, top, (int)width, (int)height);
    }
}
