namespace Mason.Code;

/// <summary>A picture handed to a model that reads images: its size, a hash and the bytes (base64 PNG or JPEG).</summary>
public sealed record DesktopFrame(int Width,int Height,string Hash,string Image);
