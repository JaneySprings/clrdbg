namespace DotNet.Debugging.Adapter;

public class UnityDebugAgent : AttachDebugAgent {
    public UnityDebugAgent(AttachConfiguration configuration, DebugSession debugSession) : base(configuration, debugSession) {
        ArgumentNullException.ThrowIfNullOrEmpty(configuration.UnityOptions?.EditorInstancePath);

        // Assemblies restored from the Unity build cache have their symbols only in this folder of the project's 'Library'
        var editorInstancePath = Path.GetFullPath(configuration.UnityOptions.EditorInstancePath);
        configuration.SymbolOptions.SearchPaths.Add(Path.Combine(Path.GetDirectoryName(editorInstancePath)!, "ScriptAssemblies"));
    }
}
