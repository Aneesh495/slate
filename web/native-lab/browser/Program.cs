using System.Runtime.InteropServices.JavaScript;

public static partial class SlateBrowser
{
    public static void Main() {}

    [JSExport]
    public static string Verify()
    {
        SlateLab.Check();
        return "Native filtered ordering, empty result, rollback and HNSW self-neighbor verified.";
    }

    [JSExport]
    public static string Query(int threshold, int limit) => SlateLab.Query(threshold, limit).ToJsonString();
    [JSExport]
    public static string Rollback() => SlateLab.Rollback().ToJsonString();
    [JSExport]
    public static string Neighbors(int x, int y, int k) => SlateLab.Neighbors(x, y, k).ToJsonString();
}
