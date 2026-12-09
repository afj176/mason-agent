namespace Mason.Code;

/// <summary>The setup helper grants read only on the PATH folders it finds; it does not know Mason's data folder.</summary>
public static partial class CodeSandboxPrograms
{
    private static partial bool Excluded(string folder) => false;
}
