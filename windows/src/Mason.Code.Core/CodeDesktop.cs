namespace Mason.Code;

/// <summary>A picture handed to a model that reads images: its size, a hash and the bytes (base64 PNG or JPEG).</summary>
public sealed record DesktopFrame(int Width,int Height,string Hash,string Image);
/// <summary>What the visual model saw: observe (with words), or a point to click (or drag from X,Y to EndX,EndY).</summary>
public sealed record PixelDecision(string Action,int X,int Y,int EndX,int EndY,string Observation);
public interface ICodeVisualVerifier : IDesktopVision { bool Enabled {get;} string VisualModel {get;} }
/// <summary>The Visual verifier role (computer-use.md §1, C13): describes a screenshot for a coding model that does not
/// read images, and finds the point of a target such as "the blue Apply button".</summary>
public interface IDesktopVision
{
    Task<PixelDecision> See(string task,DesktopFrame frame,bool observeOnly,CancellationToken ct);
}
