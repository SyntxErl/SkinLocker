namespace BmsSkins.Core;

public static class ScreenFit
{
    /// <summary>Moves a window, and shrinks it when it has to, so that all of it is inside the usable part of the screen.</summary>
    public static (double Left, double Top, double Width, double Height) Into(double left, double top, double width, double height, double areaLeft, double areaTop, double areaWidth, double areaHeight)
    {
        width = Math.Min(width, areaWidth); height = Math.Min(height, areaHeight);
        return (Math.Clamp(left, areaLeft, areaLeft + areaWidth - width), Math.Clamp(top, areaTop, areaTop + areaHeight - height), width, height);
    }
}
