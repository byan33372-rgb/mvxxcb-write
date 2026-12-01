using Mojing.Core;
using Mojing.Core.Services;

namespace Mojing.Tests.Data;

/// <summary>
/// v0.7.1 新建项目自选保存位置用例：指定父目录时在 parent/项目名/ 下创建库与附件/备份目录，
/// 无效目录/同位置重名拒绝；默认位置行为由既有用例覆盖。
/// </summary>
public sealed class ProjectCreateLocationTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>自选父目录：库文件、attachments、backups 均落在指定位置，并登记最近项目。</summary>
    [Fact]
    public async Task CreateInCustomParent_CreatesProjectSkeleton()
    {
        using var host = new DataTestHost();
        var parent = Path.Combine(host.RootPath, "external", "小说库");
        Directory.CreateDirectory(parent);

        var info = await host.Projects.CreateAsync("自选项目", parent, Ct);

        Assert.Equal(Path.Combine(parent, "自选项目", "自选项目.chajian"), info.DbPath);
        Assert.True(File.Exists(info.DbPath));
        Assert.True(Directory.Exists(Path.Combine(parent, "自选项目", "attachments")));
        Assert.True(Directory.Exists(Path.Combine(parent, "自选项目", "backups")));
        var recents = await host.Projects.GetRecentAsync(Ct);
        Assert.Contains(recents, r => string.Equals(r.DbPath, info.DbPath, StringComparison.OrdinalIgnoreCase));

        // 可正常打开（自选位置的项目与默认位置等价）
        await host.Projects.OpenAsync(info.DbPath, Ct);
    }

    /// <summary>父目录不存在：拒绝创建并给出业务异常（不产生半成品）。</summary>
    [Fact]
    public async Task CreateInMissingParent_Throws()
    {
        using var host = new DataTestHost();
        var missing = Path.Combine(host.RootPath, "not-exists");
        await Assert.ThrowsAsync<MojingException>(() => host.Projects.CreateAsync("项目甲", missing, Ct));
    }

    /// <summary>同一父目录下同名项目已存在：拒绝覆盖。</summary>
    [Fact]
    public async Task CreateDuplicateInSameParent_Throws()
    {
        using var host = new DataTestHost();
        var parent = Path.Combine(host.RootPath, "parent");
        Directory.CreateDirectory(parent);
        await host.Projects.CreateAsync("重名项目", parent, Ct);
        await Assert.ThrowsAsync<MojingException>(() => host.Projects.CreateAsync("重名项目", parent, Ct));
    }
}