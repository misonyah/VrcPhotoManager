namespace VrcPhotoManager.Models;

/// <summary>What the Best Photos analysis measured in one photo. Values are 0..1 unless noted;
/// the per-face ones are averages weighted by face size.</summary>
public class PhotoAnalysis
{
    /// <summary>Raise when what is measured changes, so stored results are redone.</summary>
    public const int CurrentVersion = 1;

    public const int LayoutWidth = 16;
    public const int LayoutHeight = 9;
    public const int LayoutSize = LayoutWidth * LayoutHeight;

    public long PhotoId { get; set; }
    public int Version { get; set; } = CurrentVersion;

    /// <summary>Detected faces when analysed - a different count now means the analysis is out of date.</summary>
    public int Faces { get; set; }

    public double Smile { get; set; }
    public double EyesClosed { get; set; }
    public double Camera { get; set; }

    /// <summary>Share of the faces that touch the photo's edge.</summary>
    public double CutOff { get; set; }

    /// <summary>Hugs, held hands, headpats, waving, peace signs.</summary>
    public double Gesture { get; set; }

    /// <summary>A menu or other interface in view.</summary>
    public double Menu { get; set; }

    /// <summary>Log of the average edge strength; only meaningful between similar photos.</summary>
    public double Sharpness { get; set; }

    /// <summary>Average brightness, 0..255.</summary>
    public double Brightness { get; set; }

    /// <summary>The photo's strongest content tags (Services.BestPhotos.TagVector).</summary>
    public byte[] Tags { get; set; } = [];

    /// <summary>16x9 brightness grid, top row first.</summary>
    public byte[] Layout { get; set; } = [];
}

/// <summary>The user's choice for one photo of a moment: keep it or not.</summary>
public class MomentChoice
{
    public long PhotoId { get; set; }

    /// <summary>Same for all photos that were on screen together.</summary>
    public string ChoiceId { get; set; } = "";
    public bool Kept { get; set; }
    public DateTime DecidedAt { get; set; }
}
