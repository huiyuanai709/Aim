using Aim;

namespace Aim.Tests;

internal sealed class TempGitRepo : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(),
        "aim-git-" + Guid.NewGuid().ToString("n"));

    public TempGitRepo()
    {
        Directory.CreateDirectory(Path);
        Git("init", "-b", "main");
        Git("config", "user.email", "aim-tests@example.com");
        Git("config", "user.name", "Aim Tests");
        Git("config", "commit.gpgsign", "false");
    }

    public void Write(string name, string contents)
    {
        var full = System.IO.Path.Combine(Path, name.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, contents);
    }

    public string Read(string name) =>
        File.ReadAllText(System.IO.Path.Combine(Path, name.Replace('/', System.IO.Path.DirectorySeparatorChar)));

    public void Git(params string[] args)
    {
        var (ok, stdout, stderr) = GitExecutor.RunGit(args, Path);
        Assert.True(ok, stderr + stdout);
    }

    public (bool ok, string stdout, string stderr) GitRaw(params string[] args) =>
        GitExecutor.RunGit(args, Path);

    public void Dispose()
    {
        if (!Directory.Exists(Path))
            return;

        foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);

        Directory.Delete(Path, true);
    }
}
