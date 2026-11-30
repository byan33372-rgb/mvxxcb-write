using System.Text;
using Mojing.Core;

namespace Mojing.Tests.Worldview;

/// <summary>
/// TC-AS01 资源服务（AD-035/067）：图片导入 sha256 内容寻址去重（同内容复用 ref_count+1）、
/// 宽高与缩略图（256px 长边 JPEG q85）落盘、引用计数随图片集增删联动、孤儿物理清理（ref_count=0 才删）。
/// </summary>
public sealed class AssetServiceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>8×8 合法 PNG 字节（Skia 自编码验证可解码，宽高断言用 8）。</summary>
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAYAAADED76LAAAABHNCSVQICAgIfAhkiAAAABVJREFUGJVjLGop/8+ABzDhkxw+CgCB6wJ8T/NJSAAAAABJRU5ErkJggg==");

    /// <summary>写临时图片文件（用例专属目录，Dispose 随宿主清理）。</summary>
    private static string WriteTempImage(WorldviewTestHost host, byte[] bytes, string name)
    {
        var path = Path.Combine(host.RootPath, name);
        Directory.CreateDirectory(host.RootPath);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>
    /// TC-AS01：同内容两次导入 → 同一资源行复用（ref_count 1→2，物理文件仅一份，缩略图一次生成）；
    /// 挂到词条图片集 → 移除 → ref_count 归 0 → DeleteIfUnreferencedAsync 物理删除原图与缩略图。
    /// </summary>
    [Fact]
    public async Task Import_DedupBySha256_AndOrphanCleanup()
    {
        using var host = new WorldviewTestHost();
        var attachmentsDir = Path.Combine(Path.GetDirectoryName(host.DbPath)!, "attachments");

        // ---- ① 首次导入：新资源登记 ref_count=1，宽高=8×8，缩略图落盘 ----
        var file1 = WriteTempImage(host, TinyPng, "img_a.png");
        var asset1 = await host.Assets.ImportAsync(1, file1, Ct);
        Assert.Equal(1, asset1.RefCount);
        Assert.Equal(8, asset1.Width);
        Assert.Equal(8, asset1.Height);
        Assert.False(string.IsNullOrEmpty(asset1.ThumbRelPath));
        Assert.True(File.Exists(Path.Combine(attachmentsDir, asset1.RelPath.Replace('/', Path.DirectorySeparatorChar))));
        Assert.True(File.Exists(Path.Combine(attachmentsDir, asset1.ThumbRelPath!.Replace('/', Path.DirectorySeparatorChar))));
        Assert.StartsWith(asset1.Sha256[..2] + "/", asset1.RelPath);         // 原图分片目录 <sha 前 2 位>/
        Assert.StartsWith("thumbs/" + asset1.Sha256[..2] + "/", asset1.ThumbRelPath); // 缩略图相对 attachments/ 完整相对路径

        // ---- ② 同内容再次导入（不同文件名）：sha256 命中 → 复用同一行 ref_count+1，不重复落盘 ----
        var file2 = WriteTempImage(host, TinyPng, "img_b.png");
        var asset2 = await host.Assets.ImportAsync(1, file2, Ct);
        Assert.Equal(asset1.Id, asset2.Id);          // 内容寻址去重
        Assert.Equal(2, asset2.RefCount);            // 引用计数 +1
        Assert.Equal(asset1.Sha256, asset2.Sha256);
        Assert.Equal(1, CountPhysicalImages(attachmentsDir)); // 物理原图仅一份

        // ---- ③ 非法输入拒绝：扩展名白名单 / 超限（AD-067）----
        var txt = WriteTempImage(host, Encoding.UTF8.GetBytes("not image"), "fake.bmp");
        await Assert.ThrowsAsync<MojingException>(() => host.Assets.ImportAsync(1, txt, Ct)); // bmp 拒绝

        // ---- ④ 词条图片集联动：AddImage（引用计数 +1）→ RemoveImage（ref−1）→ 归 0 孤儿 ----
        var entryId = await host.Entries.CreateAsync("Character", "林晚照", "", Ct);
        // 不同内容的合法 PNG：8×8 模板 + IEND 后附加字节（解码器忽略尾部，内容必然不同 → sha256 必异）
        var otherContent = WriteTempImage(host, TinyPng.Concat(new byte[] { 0x00, 0x01, 0x02 }).ToArray(), "img_c.png");
        var imageId = await host.Entries.AddImageAsync(entryId, otherContent, Ct);

        var detail = await host.Entries.GetDetailAsync(entryId, Ct);
        var image = Assert.Single(detail.Images);
        Assert.Equal(imageId, image.Id);
        Assert.Equal(8, image.Width); // 宽高读取正确

        var assetId = image.AssetId;
        var assetAfterAdd = await host.Assets.GetAsync(assetId, Ct);
        Assert.Equal(1, assetAfterAdd!.RefCount); // AddImage 经 ImportAsync 登记 ref_count=1

        await host.Entries.RemoveImageAsync(imageId, Ct); // 移除：引用计数−1，归 0 孤儿（不自动删文件）
        var assetAfterRemove = await host.Assets.GetAsync(assetId, Ct);
        Assert.Equal(0, assetAfterRemove!.RefCount);
        Assert.True(File.Exists(Path.Combine(attachmentsDir, assetAfterRemove.RelPath.Replace('/', Path.DirectorySeparatorChar))));

        // ---- ⑤ 被引用资源拒绝删除；孤儿清理后物理文件与登记行一并消失 ----
        await host.Entries.AddImageAsync(entryId, otherContent, Ct); // 重新挂一张（ref_count=1）
        var detail2 = await host.Entries.GetDetailAsync(entryId, Ct);
        await Assert.ThrowsAsync<MojingException>(
            () => host.Assets.DeleteIfUnreferencedAsync(detail2.Images[0].AssetId, Ct)); // ref≠0 拒绝
        await host.Entries.RemoveImageAsync(detail2.Images[0].Id, Ct); // 再移除 → 孤儿

        await host.Assets.DeleteIfUnreferencedAsync(assetId, Ct);     // 孤儿清理：删行+原图+缩略图
        Assert.Null(await host.Assets.GetAsync(assetId, Ct));         // 登记行已删
        Assert.False(File.Exists(Path.Combine(attachmentsDir, assetAfterRemove.RelPath.Replace('/', Path.DirectorySeparatorChar))));
        if (assetAfterRemove.ThumbRelPath is not null)
        {
            Assert.False(File.Exists(Path.Combine(attachmentsDir, assetAfterRemove.ThumbRelPath.Replace('/', Path.DirectorySeparatorChar))));
        }

        // 不存在资源删除 → 报错（防重复清理）
        await Assert.ThrowsAsync<MojingException>(() => host.Assets.DeleteIfUnreferencedAsync(assetId, Ct));
    }

    /// <summary>统计 attachments/ 下物理原图文件数（不含 thumbs）。</summary>
    private static int CountPhysicalImages(string attachmentsDir)
        => Directory.EnumerateFiles(attachmentsDir, "*", SearchOption.AllDirectories)
            .Count(p => !p.Contains("thumbs"));
}
