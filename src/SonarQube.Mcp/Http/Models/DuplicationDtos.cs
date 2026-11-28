using System.Text.Json.Serialization;

namespace SonarQube.Mcp.Http.Models;

/// <summary><c>api/duplications/show</c>: one file's duplicated blocks, and every file they appear in.</summary>
/// <remarks>
/// <para>
/// The blocks do not name their file. Each carries a <c>_ref</c>, a key into <see cref="Files"/>, so
/// reading a block means a join (C21). The file read is one of the entries, found by its key; on
/// SonarQube Cloud its <c>name</c> is the project-relative path, where the endpoint's published
/// response example shows a bare class name, which is why the tool layer derives a path from the key.
/// </para>
/// <para>
/// A directory or a project answers <c>200</c> with both collections empty, the same as a file with no
/// duplication at all. On a pull request, a file the pull request did not change is a <c>404</c>.
/// </para>
/// </remarks>
internal sealed record DuplicationsShowResponseDto
{
    /// <summary>One entry per set of blocks that repeat each other.</summary>
    [JsonPropertyName("duplications")]
    public IReadOnlyList<DuplicationDto>? Duplications { get; init; }

    /// <summary>Every file a block is in, keyed by the blocks' <c>_ref</c>.</summary>
    [JsonPropertyName("files")]
    public IReadOnlyDictionary<string, DuplicationFileDto>? Files { get; init; }
}

/// <summary>A set of blocks with the same code, in the file read and elsewhere.</summary>
internal sealed record DuplicationDto
{
    /// <summary>The blocks, in SonarQube's order. Two or more can be in the same file.</summary>
    [JsonPropertyName("blocks")]
    public IReadOnlyList<DuplicationBlockDto>? Blocks { get; init; }
}

/// <summary>One block: <see cref="Size"/> lines starting at <see cref="From"/>.</summary>
internal sealed record DuplicationBlockDto
{
    /// <summary>The block's first line, 1-based.</summary>
    [JsonPropertyName("from")]
    public int? From { get; init; }

    /// <summary>How many lines it covers, so its last line is <c>from + size - 1</c>.</summary>
    [JsonPropertyName("size")]
    public int? Size { get; init; }

    /// <summary>The key of the block's file in the response's <c>files</c>.</summary>
    [JsonPropertyName("_ref")]
    public string? Ref { get; init; }
}

/// <summary>A file a block is in.</summary>
/// <remarks>
/// <c>uuid</c>, <c>projectUuid</c> and <c>projectName</c> arrive too and are not read: the first two
/// are deprecated since 6.5, and the tool layer names a file by its path and a project by its key.
/// </remarks>
internal sealed record DuplicationFileDto
{
    /// <summary>The file's component key.</summary>
    [JsonPropertyName("key")]
    public string? Key { get; init; }

    /// <summary>The project-relative path on SonarQube Cloud.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>
    /// The key of the file's project. Absent on a pull request for a file the pull request did not
    /// change, which is in the same project.
    /// </summary>
    [JsonPropertyName("project")]
    public string? Project { get; init; }
}
