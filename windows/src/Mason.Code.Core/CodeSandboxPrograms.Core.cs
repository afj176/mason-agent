namespace Mason.Code;

public static partial class CodeSandboxPrograms
{
    private static partial bool Excluded(string folder) =>
        Within(CodeSandboxProject.DataRoot, folder) || Within(folder, CodeSandboxProject.DataRoot) || CodeSandboxSecrets.CredentialFolder(folder);
}
