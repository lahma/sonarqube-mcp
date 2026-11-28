using System;
using System.IO;

using Fallout.Common.CI.GitHubActions;

/// <summary>
/// Fallout's <see cref="GitHubActionsAttribute"/>, writing the workflow file with LF line endings on
/// every operating system.
/// </summary>
/// <remarks>
/// <para>
/// Fallout 10.5.0 opens the workflow file with a plain <see cref="StreamWriter"/>
/// (<c>ConfigurationAttributeBase.CreateStream</c>), and <c>CustomFileWriter</c> ends every line with
/// <see cref="StreamWriter.WriteLine(string)"/>, so on Windows each line ends in CRLF. The checkout is
/// LF (<c>.gitattributes</c>), so every local Windows build rewrote both workflows, and
/// <c>InvokeBuildServerConfigurationGeneration</c>, which compares the files' hashes before and after
/// generating them, warned that their configuration had changed when only the line endings had.
/// AGENTS.md hard rule 3 relies on that warning meaning a real generator change.
/// </para>
/// <para>
/// The hashes are taken around the generating process, so the file has to be written with LF, not
/// fixed afterwards. This writer is the base's - UTF-8 without a byte order mark, the file truncated -
/// with <see cref="TextWriter.NewLine"/> set to LF, and nothing else differs. The class name is in the
/// generated header (<c>[LfGitHubActions (AutoGenerate = false)]</c>); the generator id
/// (<c>GitHubActions_build</c>, <c>GitHubActions_publish</c>) comes from the host type and the name, and
/// Fallout finds the attribute by its base type, so neither changes.
/// </para>
/// <para>
/// Remove this class, and go back to <c>[GitHubActions(...)]</c>, once Fallout writes generated files
/// with <c>\n</c> itself: <c>CreateStream</c> setting <c>NewLine = "\n"</c> on its writer.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
internal sealed class LfGitHubActionsAttribute(string name, GitHubActionsImage image, params GitHubActionsImage[] images)
    : GitHubActionsAttribute(name, image, images)
{
    protected override StreamWriter CreateStream() =>
        new(File.Open(ConfigurationFile, FileMode.Create)) { NewLine = "\n" };
}
