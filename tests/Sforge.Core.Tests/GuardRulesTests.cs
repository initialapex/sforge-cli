using Sforge.Core.Guard;

namespace Sforge.Core.Tests;

/// <summary>Class A rules of T0-2, W-07b, W-08b, and T4-5.</summary>
public class GuardRulesTests
{
    private static readonly GuardContext OnTaskBranch = new(["develop", "main"], "feat/device-refresh");
    private static readonly GuardContext OnDevelop = new(["develop", "main"], "develop");

    private static string[] Rules(string command, GuardContext? context = null) =>
        GuardRules.Classify(command, context ?? OnTaskBranch).Select(f => f.Rule).Distinct().ToArray();

    [Theory]
    [InlineData("git push")]
    [InlineData("git push origin")]
    [InlineData("git push -u origin feat/device-refresh")]
    [InlineData("git push origin HEAD")]
    [InlineData("git push origin v1.2.0-rc.1")]
    [InlineData("git push origin v1.2.0-beta.2 v1.2.0-alpha.1")]
    [InlineData("git -C ../x push origin feat/a")]
    [InlineData("git commit -m \"push to develop later\"")]
    [InlineData("git branch -d feat/merged")]
    [InlineData("gh pr create --fill")]
    [InlineData("gh pr view 12")]
    [InlineData("idf.py build flash monitor")]
    [InlineData("idf.py efuse-summary")]
    [InlineData("esptool.py write_flash 0x0 app.bin")]
    [InlineData("sforge abandon 20261206-x")]
    [InlineData("echo git push origin develop")]
    public void ClassC_CommandsAreAllowed(string command) => Assert.Empty(Rules(command));

    [Theory]
    [InlineData("git push origin develop", "git-push-protected")]
    [InlineData("git push origin main", "git-push-protected")]
    [InlineData("git push origin HEAD:develop", "git-push-protected")]
    [InlineData("git push origin feat/x:refs/heads/main", "git-push-protected")]
    [InlineData("git push -f origin feat/device-refresh", "git-push-force")]
    [InlineData("git push --force-with-lease origin feat/x", "git-push-force")]
    [InlineData("git push origin +feat/x", "git-push-force")]
    [InlineData("git push origin :feat/x", "git-push-delete")]
    [InlineData("git push --delete origin feat/x", "git-push-delete")]
    [InlineData("git push --tags", "git-push-tags")]
    [InlineData("git push --all origin", "git-push-all")]
    [InlineData("git push origin v1.2.0", "git-push-release-tag")]
    [InlineData("git push origin refs/tags/v2.0.0", "git-push-release-tag")]
    [InlineData("git branch -D feat/x", "git-branch-force-delete")]
    [InlineData("git branch --delete --force feat/x", "git-branch-force-delete")]
    [InlineData("gh pr merge 12 --merge", "gh-pr-merge")]
    [InlineData("glab mr merge 7", "glab-mr-merge")]
    [InlineData("gh release create v1.0.0", "gh-release")]
    [InlineData("gh repo create sforge --public", "gh-repo")]
    [InlineData("sforge abandon 20261206-x --yes", "sforge-abandon")]
    [InlineData("espefuse.py --port COM3 burn_efuse JTAG_DISABLE", "esp-efuse")]
    [InlineData("python -m espefuse burn_key BLOCK_KEY0 key.bin", "esp-efuse")]
    [InlineData("idf.py efuse-burn", "esp-efuse")]
    [InlineData("idf.py -p COM3 erase-flash", "esp-erase")]
    [InlineData("idf.py encrypted-flash", "esp-security")]
    [InlineData("esptool.py --chip esp32c6 erase_flash", "esp-erase")]
    [InlineData("STM32_Programmer_CLI -c port=SWD -ob RDP=0xBB", "stm32-option-bytes")]
    [InlineData("STM32_Programmer_CLI -c port=SWD -e all", "stm32-option-bytes")]
    [InlineData("nrfjprog --recover", "nrf-erase")]
    [InlineData("west flash --erase", "west-erase")]
    public void ClassA_CommandsNeedConfirmation(string command, string rule)
    {
        Assert.Contains(rule, Rules(command));

        // The cheap pre-check must never skip a class A command.
        Assert.True(GuardRules.MayMatch(command));
    }

    [Theory]
    [InlineData("dotnet build")]
    [InlineData("git status")]
    [InlineData("ls -la")]
    public void MayMatch_SkipsCommandsThatNoRuleLooksAt(string command) => Assert.False(GuardRules.MayMatch(command));

    [Fact]
    public void PushWithoutRefspec_DependsOnTheCurrentBranch()
    {
        Assert.Empty(Rules("git push origin", OnTaskBranch));
        Assert.Contains("git-push-protected", Rules("git push origin", OnDevelop));
        Assert.Contains("git-push-protected", Rules("git push origin HEAD", OnDevelop));
    }

    [Fact]
    public void EveryCommandOfACompoundLineIsChecked()
    {
        Assert.Contains("git-push-protected", Rules("git add . && git commit -m x && git push origin develop"));
        Assert.Contains("git-push-protected", Rules("git status; git push origin main"));
        Assert.Contains("git-push-protected", Rules("git fetch\ngit push origin main"));
        Assert.Contains("gh-pr-merge", Rules("cd repo; if ($?) { gh pr merge 3 }"));
        Assert.Contains("git-push-protected", Rules("(git push origin develop)"));
        Assert.Contains("git-push-protected", Rules("(cd repo && echo $(date)); git push origin main"));
    }

    [Fact]
    public void FullPathsAndExtensionsAreRecognized()
    {
        Assert.Contains("git-push-protected", Rules("\"C:\\Program Files\\Git\\cmd\\git.exe\" push origin develop"));
        Assert.Contains("sforge-abandon", Rules("& \"C:/x/bin/sforge.exe\" abandon 20261206-x --yes"));
    }

    [Fact]
    public void CustomProtectedBranches_AreHonored()
    {
        var context = new GuardContext(["dev", "master"], "feat/x");
        Assert.Contains("git-push-protected", Rules("git push origin master", context));
        Assert.Empty(Rules("git push origin develop", context));
    }
}
