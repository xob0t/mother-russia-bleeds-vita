// Mother Russia Bleeds' part of DowngradeBuild (kit:unity/DowngradeBuild.cs).
public static partial class DowngradeBuild
{
    const string VitaContentId = "IV0000-{0}_00-0000000000000000";

    static partial void PortConfigure()
    {
        ContentId = VitaContentId;
        ShortTitle = "MR Bleeds";
    }
}
