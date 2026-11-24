using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Tools;

/// <summary>What the bash path guard takes for a path: the commands a coordinator's children really ran, and the ones that must still ask.</summary>
public class BashPathGuardExpressionTests
{
    const string Work = @"C:\Users\Terrah\Desktop";
    const string Temp = @"C:\Users\Terrah\AppData\Local\Temp\";

    static BashPathScan Scan(string command) => BashPathGuard.Scan(command, Work, Temp, ShellKind.Bash);

    // The children's commands, as stored (`find`, `sed`, `tr`, `grep` and `/tmp` files), working in the Desktop folder.
    [Theory]
    [InlineData("""find "C:/Users/Terrah/Desktop" -type f \( -iname "*.png" -o -iname "*.jpg" \) -print > /tmp/image_files_raw.txt; wc -l < /tmp/image_files_raw.txt""")]
    [InlineData("""grep -i "\.svg$" /tmp/image_files_raw.txt; for ext in jpe jfif; do n=$(grep -c -i "\.${ext}$" /tmp/image_files_raw.txt); echo "$ext: $n"; done""")]
    [InlineData("""sed 's|/|\\|g' /tmp/image_files_raw.txt > /tmp/image_files_final.txt; wc -l < /tmp/image_files_final.txt; head -5 /tmp/image_files_final.txt""")]
    [InlineData("""sed 's://:\\:g' /tmp/image_files_raw.txt > /tmp/image_files_final.txt; grep -c "/" /tmp/image_files_final.txt""")]
    [InlineData("""tr '/' '\' < /tmp/image_files_raw.txt > /tmp/image_files_final.txt; grep -c "/" /tmp/image_files_final.txt""")]
    [InlineData("""cd /tmp && pwd -W""")]
    [InlineData("""find "C:/Users/Terrah/Desktop" -type f \( -iname "*.ps1" -o -iname "*.js" \) | sort | wc -l""")]
    public void The_commands_the_children_ran_name_no_outside_path(string command)
    {
        OnlyOn.Windows();
        Assert.Empty(Scan(command).Outside);
    }

    [Theory]
    [InlineData("""grep -rl '/\.[^/]+/' src""")]
    [InlineData("""grep -E "/(node_modules|\.git)/" list.txt""")]
    [InlineData("""sed -e 's/\//\\/g' list.txt""")]
    [InlineData("""sed "s/a/b/" list.txt""")]
    [InlineData("""sed 'y/abc/xyz/' list.txt""")]
    [InlineData("""awk -F/ '{print $2}' list.txt""")]
    public void A_regex_or_sed_expression_is_not_a_path(string command)
    {
        OnlyOn.Windows();
        Assert.Empty(Scan(command).Outside);
    }

    [Theory]
    [InlineData("""--out=/tmp/x""")]
    [InlineData("""-o/tmp/x""")]
    [InlineData(""">>/tmp/x""")]
    [InlineData(""">"/tmp/x" """)]
    [InlineData("""--out="/tmp/x" """)]
    public void Tmp_is_the_temp_folder_after_quotes_redirects_equals_and_a_short_flag(string argument)
    {
        OnlyOn.Windows();
        Assert.Empty(Scan("tool " + argument).Outside);
    }

    [Theory]
    [InlineData("""cat '/c/Users/x/a.txt'""")]
    [InlineData("""cat "/etc/hosts" """)]
    [InlineData("""echo x > /c/Windows/x""")]
    [InlineData("""cp x /etc/""")]
    [InlineData("""cat "C:\Windows\win.ini" """)]
    [InlineData("""tool --out=/c/Windows/x""")]
    public void A_real_outside_path_still_asks(string command)
    {
        OnlyOn.Windows();
        Assert.NotEmpty(Scan(command).Outside);
    }
}
