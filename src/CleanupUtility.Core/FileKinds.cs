namespace CleanupUtility.Core;

public enum FileKind { Video, Image, Audio, Archive, DiskImage, Program, GameData, Document, Code, System, Other }

/// <summary>Groups extensions into broad kinds for the treemap colors and the File Types view.</summary>
public static class FileKinds
{
    private static readonly Dictionary<string, FileKind> Map = Build();

    private static Dictionary<string, FileKind> Build()
    {
        var m = new Dictionary<string, FileKind>(StringComparer.OrdinalIgnoreCase);
        void Add(FileKind k, string exts) { foreach (var e in exts.Split(' ')) m["." + e] = k; }
        Add(FileKind.Video, "mp4 mkv mov avi wmv webm m4v mts m2ts flv mpg mpeg");
        Add(FileKind.Image, "jpg jpeg png gif bmp tif tiff webp heic heif raw cr2 nef arw dng psd svg ico");
        Add(FileKind.Audio, "mp3 wav flac aac m4a ogg wma opus aiff");
        Add(FileKind.Archive, "zip rar 7z tar gz tgz xz bz2 zst cab");
        Add(FileKind.DiskImage, "iso img vhd vhdx vmdk vdi dmg wim esd");
        Add(FileKind.Program, "exe dll msi msix appx sys ocx node so pyd");
        Add(FileKind.GameData, "pak upk uasset ucas utoc vpk bsa ba2 forge bundle assets resource map wad");
        Add(FileKind.Document, "pdf doc docx xls xlsx ppt pptx txt rtf odt ods odp md epub csv");
        Add(FileKind.Code, "cs js ts tsx jsx py java c cpp h hpp rs go json xml yaml yml html css lua gd pdb obj lib");
        Add(FileKind.System, "log etl dmp tmp db dat bin cache idx sqlite ldb pf evtx cat mum manifest");
        return m;
    }

    public static FileKind Of(string extension) =>
        Map.TryGetValue(extension, out var k) ? k : FileKind.Other;

    public static string Label(FileKind k) => k switch
    {
        FileKind.DiskImage => "Disk images",
        FileKind.Program => "Programs",
        FileKind.GameData => "Game data",
        FileKind.Document => "Documents",
        FileKind.Code => "Code",
        FileKind.System => "System and caches",
        FileKind.Other => "Other",
        _ => k + "s",
    };

    /// <summary>Base color for a kind, as 0xRRGGBB.</summary>
    public static uint Color(FileKind k) => k switch
    {
        FileKind.Video => 0xE0566E,
        FileKind.Image => 0xE8A33D,
        FileKind.Audio => 0xC774E8,
        FileKind.Archive => 0x4FB0E8,
        FileKind.DiskImage => 0x3D7BE8,
        FileKind.Program => 0x5BD69A,
        FileKind.GameData => 0x9ACD4B,
        FileKind.Document => 0xF2D45C,
        FileKind.Code => 0x48C9C0,
        FileKind.System => 0x8C93A3,
        _ => 0xA9876A,
    };
}
