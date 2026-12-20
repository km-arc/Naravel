using System.Text;
using System.Text.RegularExpressions;

namespace Naravel.Tests.Shared;

public static class DocSnippets
{
    public static Stream OpenJsonBlock(string packageName, int blockIndex = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        ArgumentOutOfRangeException.ThrowIfNegative(blockIndex);
        if (Path.GetFileName(packageName) != packageName)
            throw new ArgumentException("Use a package name, not a path.", nameof(packageName));

        var assemblyPath = typeof(DocSnippets).Assembly.Location;
        var assemblyDirectory = Path.GetDirectoryName(assemblyPath);
        if (string.IsNullOrWhiteSpace(assemblyDirectory))
            throw new InvalidOperationException($"Could not determine the test assembly directory from '{assemblyPath}'.");

        var repositoryRoot = FindRepositoryRoot(assemblyDirectory);
        var pagePath = Path.Combine(repositoryRoot, "docs", "nuget", $"Naravel.{packageName}.md");
        if (!File.Exists(pagePath))
            throw new FileNotFoundException($"NuGet package page '{pagePath}' was not found.", pagePath);

        var markdown = File.ReadAllText(pagePath);
        var blocks = Regex.Matches(
            markdown,
            @"^```json[ \t]*\r?\n(?<json>.*?)^```[ \t]*\r?$",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        if (blockIndex >= blocks.Count)
            throw new InvalidDataException(
                $"NuGet package page '{pagePath}' has {blocks.Count} fenced JSON block(s); requested block index {blockIndex}.");

        return new MemoryStream(Encoding.UTF8.GetBytes(blocks[blockIndex].Groups["json"].Value), writable: false);
    }

    private static string FindRepositoryRoot(string startingDirectory)
    {
        DirectoryInfo? directory = new(startingDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Naravel.slnx")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not find Naravel.slnx above the test assembly directory '{startingDirectory}'.");
    }
}
