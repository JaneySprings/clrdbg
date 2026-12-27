using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DotNet.Debugging.Engine.Enums;
using DotNet.Debugging.Engine.Extensions;
using DotNet.Debugging.Engine.Models;

namespace DotNet.Debugging.Engine.Metadata;

// Reads the metadata of a module and, when available, its portable PDB. The metadata comes from the PE image of
// a module with one, or from a copy of the runtime's metadata for a dynamic (Reflection.Emit) module, which has
// neither an image nor symbols
internal sealed class ModuleMetadataReader : IDisposable {
    // https://github.com/dotnet/roslyn/blob/main/src/Dependencies/CodeAnalysis.Debugging/PortableCustomDebugInfoKinds.cs
    private static readonly Guid asyncMethodSteppingInformationGuid = new Guid("54FD2AC5-E925-401A-9C2A-F94F171072F8");
    private static readonly Guid stateMachineHoistedLocalScopesGuid = new Guid("6DA9A61E-F8C7-4874-BE62-68BC5630DF71");
    private static readonly Guid tupleElementNamesGuid = new Guid("ED9FDF71-8879-4747-8ED3-FE5EDE3CE710");
    private static readonly Guid sourceLinkGuid = new Guid("CC110556-A091-4D38-9FEC-25AB9A351A6A");
    private static readonly Guid sha1AlgorithmGuid = new Guid("ff1816ec-aa5e-4d10-87f7-6f4963833460");
    private static readonly Guid sha256AlgorithmGuid = new Guid("8829d00f-11b8-4213-878b-770e8597ac16");
    private const ushort PortableCodeViewVersionMagic = 0x504d;
    // Two documents differing in case only are distinct files on Linux, the same file elsewhere
    private static readonly StringComparison ExactPathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private readonly PEReader? peReader;
    // The metadata of a dynamic module. Allocated on the pinned heap, where the GC never moves it, so the reader
    // can address it for as long as the array is referenced - nothing has to be freed when a reader is replaced
    private readonly byte[]? metadataImage;
    private MetadataReaderProvider? pdbProvider;
    private SourceLinkMap? sourceLinkMap;
    private bool sourceLinkMapLoaded;
    private DebugDirectoryEntry codeViewEntry;

    public MetadataReader PeMetadataReader { get; }
    public MetadataReader? PdbMetadataReader { get; private set; }
    // Path of the external portable PDB the symbols were read from, null for embedded or missing symbols
    public string? SymbolFilePath { get; private set; }
    public Guid Mvid { get; }
    public bool HasSymbols => PdbMetadataReader != null;

    private ModuleMetadataReader(PEReader peReader) {
        this.peReader = peReader;
        PeMetadataReader = peReader.GetMetadataReader(MetadataReaderOptions.None);
        Mvid = PeMetadataReader.GetGuid(PeMetadataReader.GetModuleDefinition().Mvid);
    }
    private unsafe ModuleMetadataReader(byte[] metadataImage) {
        this.metadataImage = metadataImage;
        PeMetadataReader = new MetadataReader((byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(metadataImage)), metadataImage.Length, MetadataReaderOptions.None);
        Mvid = PeMetadataReader.GetGuid(PeMetadataReader.GetModuleDefinition().Mvid);
    }

    public static ModuleMetadataReader? TryLoad(string assemblyPath) {
        if (!File.Exists(assemblyPath))
            return null;
        try {
            using var stream = File.OpenRead(assemblyPath);
            return Load(stream, assemblyPath);
        }
        catch {
            return null;
        }
    }
    public static ModuleMetadataReader? TryLoad(byte[] image) {
        try {
            using var stream = new MemoryStream(image, writable: false);
            return Load(stream, null);
        }
        catch {
            return null;
        }
    }
    // The raw metadata of a dynamic module, as the runtime's metadata importer holds it. It is copied: the runtime
    // replaces that buffer every time the module gains a type, so it cannot be addressed beyond this call
    public static unsafe ModuleMetadataReader? TryLoad(nint metadata, int size) {
        if (metadata == 0 || size <= 0)
            return null;
        try {
            var image = GC.AllocateUninitializedArray<byte>(size, pinned: true);
            new ReadOnlySpan<byte>((void*)metadata, size).CopyTo(image);
            return new ModuleMetadataReader(image);
        }
        catch {
            return null;
        }
    }

    // The metadata as one block for the expression compiler, addressable for as long as this reader is
    public unsafe (nint Pointer, int Size) GetMetadataStorage() {
        return ((nint)PeMetadataReader.MetadataPointer, PeMetadataReader.MetadataLength);
    }

    public Version? GetAssemblyVersion() {
        try {
            return PeMetadataReader.IsAssembly ? PeMetadataReader.GetAssemblyDefinition().Version : null;
        }
        catch {
            return null;
        }
    }
    // Whether the compiler marked the assembly [Debuggable] with the optimizations disabled, as a Debug build does
    public bool IsBuiltWithoutOptimizations() {
        var reader = PeMetadataReader;
        if (!reader.IsAssembly)
            return false;
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes()) {
            var attribute = reader.GetCustomAttribute(handle);
            if (reader.GetAttributeTypeName(attribute) != AttributeNames.Debuggable)
                continue;
            // A prolog, then the arguments: 'DebuggingModes' or the 'isJITTrackingEnabled, isJITOptimizerDisabled' pair
            var value = reader.GetBlobReader(attribute.Value);
            value.ReadUInt16();
            if (value.RemainingBytes >= sizeof(int) + sizeof(ushort))
                return ((DebuggableAttribute.DebuggingModes)value.ReadInt32()).HasFlag(DebuggableAttribute.DebuggingModes.DisableOptimizations);
            value.ReadBoolean();
            return value.ReadBoolean();
        }
        return false;
    }
    // The managed entry point (MethodDef token) of the assembly, null when it has none (libraries, native entry points)
    public int? GetEntryPointToken() {
        var corHeader = peReader?.PEHeaders.CorHeader;
        if (corHeader == null || (corHeader.Flags & CorFlags.NativeEntryPoint) != 0)
            return null;

        var entryPointToken = corHeader.EntryPointTokenOrRelativeVirtualAddress;
        if (entryPointToken >> 24 != 0x06)
            return null;
        return entryPointToken;
    }

    // Methods without any sequence points, like the compiler's '<Main>' bridge over an async Main - Just
    // My Code treats them as non-user code, there is no source to stop in
    public IEnumerable<int> GetMethodsWithoutSequencePoints() {
        var reader = PdbMetadataReader;
        if (reader == null)
            yield break;
        foreach (var handle in reader.MethodDebugInformation) {
            if (reader.GetMethodDebugInformation(handle).SequencePointsBlob.IsNil)
                yield return MetadataTokens.GetToken(handle.ToDefinitionHandle());
        }
    }

    // Methods marked [DebuggerNonUserCode], [DebuggerStepThrough] or [DebuggerHidden], directly or through their type -
    // the same rule 'IsNonUserMethod' applies to a frame under Just My Code
    public IEnumerable<int> GetMethodsMarkedNonUserCode() {
        var reader = PeMetadataReader;
        foreach (var handle in reader.CustomAttributes) {
            var attribute = reader.GetCustomAttribute(handle);
            if (!AttributeNames.JustMyCodeNonUserMethodAttributes.Contains(reader.GetAttributeTypeName(attribute)))
                continue;
            if (attribute.Parent.Kind == HandleKind.MethodDefinition) {
                yield return MetadataTokens.GetToken(attribute.Parent);
            }
            else if (attribute.Parent.Kind == HandleKind.TypeDefinition) {
                foreach (var methodHandle in reader.GetTypeDefinition((TypeDefinitionHandle)attribute.Parent).GetMethods())
                    yield return MetadataTokens.GetToken(methodHandle);
            }
        }
    }

    public SourceLocation? GetSourceLocation(int methodToken, int ilOffset) {
        var reader = PdbMetadataReader;
        if (reader == null)
            return null;

        var debugInformation = reader.GetMethodDebugInformation(MetadataTokens.MethodDefinitionHandle(methodToken));
        if (debugInformation.SequencePointsBlob.IsNil)
            return null;

        // The visible sequence point at the offset, or the closest one before it: a step at the end of a method has no exact match
        var match = FindSequencePoint(debugInformation, ilOffset, includeHidden: false);
        if (match == null)
            return null;

        var document = match.Value.Document.IsNil ? debugInformation.Document : match.Value.Document;
        return CreateLocation(reader, document, match.Value);
    }
    // The location a frame is shown at: 'GetSourceLocation', except inside an exception handler the compiler hid - the
    // catch around an async method's body, a hidden finally - where no statement runs and the frame gets no line. Hidden
    // code elsewhere (a method awaiting a call sits in the hidden code after its await) keeps the statement before it,
    // as the runtime's own stack traces do
    public SourceLocation? GetFrameLocation(int methodToken, int ilOffset) {
        if (IsInHiddenRegion(methodToken, ilOffset) && IsInExceptionHandler(methodToken, ilOffset))
            return null;
        return GetSourceLocation(methodToken, ilOffset);
    }
    // The sequence point at the offset, or the closest one before it
    private static SequencePoint? FindSequencePoint(MethodDebugInformation debugInformation, int ilOffset, bool includeHidden) {
        SequencePoint? closest = null;
        foreach (var point in debugInformation.GetSequencePoints()) {
            if ((point.IsHidden && !includeHidden) || point.Offset > ilOffset)
                continue;
            if (closest == null || point.Offset > closest.Value.Offset)
                closest = point;
        }
        return closest;
    }
    // Whether the offset lies in a catch, finally, fault or filter block of the method; false when the body cannot be
    // read (a dynamic module has no image)
    private bool IsInExceptionHandler(int methodToken, int ilOffset) {
        try {
            if (peReader == null)
                return false;
            var method = PeMetadataReader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(methodToken));
            if (method.RelativeVirtualAddress == 0)
                return false;
            foreach (var region in peReader.GetMethodBody(method.RelativeVirtualAddress).ExceptionRegions) {
                if (ilOffset >= region.HandlerOffset && ilOffset < region.HandlerOffset + region.HandlerLength)
                    return true;
                if (region.Kind == ExceptionRegionKind.Filter && ilOffset >= region.FilterOffset && ilOffset < region.HandlerOffset)
                    return true;
            }
            return false;
        }
        catch {
            return false;
        }
    }
    // 'status' explains a null: no document for the file ('Unbound'), one whose content differs from the file
    // ('SourceMismatch'), or no code at the line ('NoCode')
    public ResolvedBreakpoint? ResolveBreakpoint(string filePath, int line, int? column, SourceFileMapper sourceFileMapper, bool requireExactSource, out BreakpointStatus status) {
        status = BreakpointStatus.Unbound;
        var reader = PdbMetadataReader;
        if (reader == null)
            return null;

        var documentHandle = FindDocument(reader, filePath, sourceFileMapper, requireExactSource, out var matchKind, out var sourceMismatch);
        if (documentHandle.IsNil) {
            if (sourceMismatch)
                status = BreakpointStatus.SourceMismatch;
            return null;
        }

        var match = SequencePointResolver.Resolve(reader, documentHandle, line, column);
        if (match == null) {
            status = BreakpointStatus.NoCode;
            return null;
        }
        status = BreakpointStatus.Bound;
        return new ResolvedBreakpoint(match.MethodToken, match.Point.Offset, CreateLocation(reader, documentHandle, match.Point), matchKind);
    }
    public ResolvedBreakpoint? ResolveMethodEntry(int methodToken) {
        var reader = PdbMetadataReader;
        if (reader == null)
            return null;

        var debugInformation = reader.GetMethodDebugInformation(MetadataTokens.MethodDefinitionHandle(methodToken));
        if (debugInformation.SequencePointsBlob.IsNil) {
            // An async or iterator method has no code of its own, its source is in the state machine's MoveNext
            var moveNextToken = GetStateMachineMoveNextToken(methodToken);
            return moveNextToken == null ? null : ResolveMethodEntry(moveNextToken.Value);
        }
        // The first sequence point with source; a method that has none (only hidden ones) offers no entry to stop at
        foreach (var point in debugInformation.GetSequencePoints()) {
            if (point.IsHidden)
                continue;
            var document = point.Document.IsNil ? debugInformation.Document : point.Document;
            if (document.IsNil)
                return null;
            return new ResolvedBreakpoint(methodToken, point.Offset, CreateLocation(reader, document, point), DocumentMatchKind.Path);
        }
        return null;
    }

    // The entry to stop at for 'stopAtEntry': the entry point's first statement, or that of the method behind the
    // compiler's '<Main>' bridge over an async Main (the bridge has no source of its own)
    public ResolvedBreakpoint? ResolveEntryPoint(int entryPointToken) {
        var resolved = ResolveMethodEntry(entryPointToken);
        if (resolved != null)
            return resolved;

        var reader = PeMetadataReader;
        var bridge = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(entryPointToken));
        if (reader.GetString(bridge.Name) != "<Main>")
            return null;
        foreach (var handle in reader.GetTypeDefinition(bridge.GetDeclaringType()).GetMethods()) {
            var name = reader.GetString(reader.GetMethodDefinition(handle).Name);
            if (name == "Main" || name == "<Main>$")
                return ResolveMethodEntry(MetadataTokens.GetToken(handle));
        }
        return null;
    }
    // The 'MoveNext' of the state machine an async or iterator method compiles to, null for any other method
    public int? GetStateMachineMoveNextToken(int kickoffMethodToken) {
        var reader = PdbMetadataReader;
        if (reader == null)
            return null;

        var kickoffHandle = MetadataTokens.MethodDefinitionHandle(kickoffMethodToken);
        foreach (var handle in reader.MethodDebugInformation) {
            if (reader.GetMethodDebugInformation(handle).GetStateMachineKickoffMethod() == kickoffHandle)
                return MetadataTokens.GetToken(handle.ToDefinitionHandle());
        }
        return null;
    }

    // The names of the locals in scope at 'ilOffset' by slot index; a slot without a name (a compiler temporary, a
    // hidden local) is absent
    public Dictionary<int, string> GetLocalVariableNames(int methodToken, int ilOffset) {
        var names = new Dictionary<int, string>();
        var reader = PdbMetadataReader;
        if (reader == null)
            return names;

        foreach (var scopeHandle in reader.GetLocalScopes(MetadataTokens.MethodDefinitionHandle(methodToken))) {
            var scope = reader.GetLocalScope(scopeHandle);
            if (ilOffset < scope.StartOffset || ilOffset >= scope.EndOffset)
                continue;

            foreach (var variableHandle in scope.GetLocalVariables()) {
                var variable = reader.GetLocalVariable(variableHandle);
                if (variable.Attributes == LocalVariableAttributes.DebuggerHidden || variable.Name.IsNil)
                    continue;
                names.TryAdd(variable.Index, reader.GetString(variable.Name));
            }
        }
        return names;
    }
    // The element names of the tuple typed locals in scope at 'ilOffset', by slot: '(string Name, int Count) pair' gives
    // ["Name", "Count"], an unnamed position is empty
    public Dictionary<int, string[]> GetLocalTupleElementNames(int methodToken, int ilOffset) {
        var result = new Dictionary<int, string[]>();
        var reader = PdbMetadataReader;
        if (reader == null)
            return result;

        foreach (var scopeHandle in reader.GetLocalScopes(MetadataTokens.MethodDefinitionHandle(methodToken))) {
            var scope = reader.GetLocalScope(scopeHandle);
            if (ilOffset < scope.StartOffset || ilOffset >= scope.EndOffset)
                continue;
            foreach (var variableHandle in scope.GetLocalVariables()) {
                foreach (var handle in reader.GetCustomDebugInformation(variableHandle)) {
                    var debugInformation = reader.GetCustomDebugInformation(handle);
                    if (reader.GetGuid(debugInformation.Kind) != tupleElementNamesGuid)
                        continue;
                    var names = System.Text.Encoding.UTF8.GetString(reader.GetBlobBytes(debugInformation.Value)).Split('\0');
                    result.TryAdd(reader.GetLocalVariable(variableHandle).Index, names);
                }
            }
        }
        return result;
    }
    // The scopes of a state machine's hoisted locals in slot order ('<i>5__4' is slot 4): the IL ranges of MoveNext in
    // which each one is in scope; empty when the compiler recorded none
    public List<HoistedLocalScope> GetHoistedLocalScopes(int methodToken) {
        var result = new List<HoistedLocalScope>();
        var reader = PdbMetadataReader;
        if (reader == null)
            return result;
        foreach (var handle in reader.GetCustomDebugInformation(MetadataTokens.EntityHandle(methodToken))) {
            var debugInformation = reader.GetCustomDebugInformation(handle);
            if (reader.GetGuid(debugInformation.Kind) != stateMachineHoistedLocalScopesGuid)
                continue;
            var blobReader = reader.GetBlobReader(debugInformation.Value);
            while (blobReader.RemainingBytes >= 8)
                result.Add(new HoistedLocalScope((int)blobReader.ReadUInt32(), (int)blobReader.ReadUInt32()));
        }
        return result;
    }
    // The IL range of the statement containing 'ilOffset': its sequence point up to the next one.
    // 'endOffset' equals 'startOffset' when the statement is the last one of the method
    public bool TryGetStepRange(int methodToken, int ilOffset, out int startOffset, out int endOffset) {
        startOffset = ilOffset;
        endOffset = ilOffset;

        var reader = PdbMetadataReader;
        if (reader == null)
            return false;

        var debugInformation = reader.GetMethodDebugInformation(MetadataTokens.MethodDefinitionHandle(methodToken));
        if (debugInformation.SequencePointsBlob.IsNil)
            return false;

        var points = debugInformation.GetSequencePoints()
            .Where(it => it.StartLine != 0 && !it.IsHidden)
            .OrderBy(it => it.Offset)
            .ToList();
        if (points.Count == 0)
            return false;

        // The last point at or before the offset may not exist (e.g. offset 0 without a sequence point)
        var startIndex = points.FindLastIndex(it => it.Offset <= ilOffset);
        var endIndex = points.FindIndex(it => it.Offset > ilOffset);
        if (startIndex >= 0)
            startOffset = points[startIndex].Offset;
        endOffset = endIndex >= 0 ? points[endIndex].Offset : startOffset;
        return true;
    }
    // Whether 'ilOffset' lies in a hidden region: code the compiler generated between statements, marked
    // by a sequence point that names no source line - the finally a 'using' compiles to, the leave out of a
    // try guarded by a finally, the dispatch of a pattern switch, or the yield/resume machinery of an 'await'
    public bool IsInHiddenRegion(int methodToken, int ilOffset) {
        return GetHiddenRegionStart(methodToken, ilOffset) != null;
    }
    // The offset of the hidden sequence point whose region 'ilOffset' lies in: the closest sequence point at or
    // before the offset, when it is hidden. Null when that point names a source line
    private int? GetHiddenRegionStart(int methodToken, int ilOffset) {
        var reader = PdbMetadataReader;
        if (reader == null)
            return null;
        var debugInformation = reader.GetMethodDebugInformation(MetadataTokens.MethodDefinitionHandle(methodToken));
        if (debugInformation.SequencePointsBlob.IsNil)
            return null;
        var closest = FindSequencePoint(debugInformation, ilOffset, includeHidden: true);
        return closest?.IsHidden == true ? closest.Value.Offset : null;
    }
    // The offset of the first sequence point with source at or after 'ilOffset'
    public int? GetNextSequencePointOffset(int methodToken, int ilOffset) {
        var reader = PdbMetadataReader;
        if (reader == null)
            return null;

        var debugInformation = reader.GetMethodDebugInformation(MetadataTokens.MethodDefinitionHandle(methodToken));
        foreach (var point in debugInformation.GetSequencePoints()) {
            if (point.StartLine == 0 || point.IsHidden)
                continue;
            if (point.Offset >= ilOffset)
                return point.Offset;
        }
        return null;
    }
    public AsyncMethodInfo? GetAsyncMethodInfo(int methodToken) {
        var reader = PdbMetadataReader;
        if (reader == null)
            return null;

        var result = new AsyncMethodInfo();
        foreach (var handle in reader.GetCustomDebugInformation(MetadataTokens.EntityHandle(methodToken))) {
            var debugInformation = reader.GetCustomDebugInformation(handle);
            if (reader.GetGuid(debugInformation.Kind) != asyncMethodSteppingInformationGuid)
                continue;

            var blobReader = reader.GetBlobReader(debugInformation.Value);
            blobReader.ReadUInt32(); // catch handler offset
            while (blobReader.Offset < blobReader.Length) {
                var yieldOffset = blobReader.ReadUInt32();
                var resumeOffset = blobReader.ReadUInt32();
                blobReader.ReadCompressedInteger(); // MoveNext method token
                result.Awaits.Add(new AwaitInfo(yieldOffset, resumeOffset));
            }
        }
        if (result.Awaits.Count == 0)
            return null;

        var methodDebugInformation = reader.GetMethodDebugInformation(MetadataTokens.MethodDefinitionHandle(methodToken));
        if (methodDebugInformation.SequencePointsBlob.IsNil)
            return null;

        var hasUserCode = false;
        foreach (var point in methodDebugInformation.GetSequencePoints()) {
            if (point.StartLine == 0 || point.IsHidden || point.Offset < 0)
                continue;
            result.LastUserCodeOffset = point.Offset;
            hasUserCode = true;
        }
        return hasUserCode ? result : null;
    }
    // The IL offset of the catch the compiler put around the body of an async method whose exception is bound to escape:
    // an async entry point (the synthesized '<Main>' rethrows the task's exception) or an 'async void' method or lambda
    // (the builder rethrows on the synchronization context). Recorded as offset + 1 for those methods only; null otherwise
    public uint? GetAsyncCatchHandlerOffset(int methodToken) {
        var reader = PdbMetadataReader;
        if (reader == null)
            return null;
        foreach (var handle in reader.GetCustomDebugInformation(MetadataTokens.EntityHandle(methodToken))) {
            var debugInformation = reader.GetCustomDebugInformation(handle);
            if (reader.GetGuid(debugInformation.Kind) != asyncMethodSteppingInformationGuid)
                continue;
            var catchHandlerOffset = reader.GetBlobReader(debugInformation.Value).ReadUInt32();
            return catchHandlerOffset == 0 ? null : catchHandlerOffset - 1;
        }
        return null;
    }
    // Whether 'ilOffset' lies in the continuation of an await: the hidden region of the await machinery, at or past
    // the yield or resume point, where the method goes on once the awaited task is done. A step out of the awaited
    // method ends there, and the awaiting statement is the line to report for it. The region is the one of the
    // offset's own hidden sequence point: the hidden finally or cleanup that may follow the machinery within the
    // same statement (a 'using' with an await as its body) starts a region of its own and is no continuation
    public bool IsAwaitContinuation(int methodToken, int ilOffset) {
        var asyncInfo = GetAsyncMethodInfo(methodToken);
        if (asyncInfo == null)
            return false;
        var regionStart = GetHiddenRegionStart(methodToken, ilOffset);
        if (regionStart == null)
            return false;
        return asyncInfo.Awaits.Any(it => IsBetween(it.YieldOffset, regionStart.Value, ilOffset) || IsBetween(it.ResumeOffset, regionStart.Value, ilOffset));
    }
    private static bool IsBetween(uint offset, int start, int end) {
        return offset >= start && offset <= end;
    }
    public string? GetSourceLink(string documentPath) {
        if (!sourceLinkMapLoaded) {
            sourceLinkMapLoaded = true;
            sourceLinkMap = ReadSourceLinkMap();
        }
        return sourceLinkMap?.GetUrl(documentPath);
    }

    public void Dispose() {
        pdbProvider?.Dispose();
        peReader?.Dispose();
    }

    private static ModuleMetadataReader? Load(Stream stream, string? assemblyPath) {
        var peReader = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);
        try {
            var result = new ModuleMetadataReader(peReader);
            result.LoadSymbols(peReader, assemblyPath);
            return result;
        }
        catch {
            peReader.Dispose();
            return null;
        }
    }
    // The file name and signature of the PDB the module was linked against, from the CodeView debug directory
    public bool TryGetPdbSignature(out string symbolFileName, out Guid pdbGuid) {
        symbolFileName = string.Empty;
        pdbGuid = Guid.Empty;
        if (peReader == null || codeViewEntry.DataSize == 0)
            return false;
        try {
            var codeViewData = peReader.ReadCodeViewDebugDirectoryData(codeViewEntry);
            symbolFileName = Path.GetFileName(codeViewData.Path);
            pdbGuid = codeViewData.Guid;
            return symbolFileName.Length > 0;
        }
        catch {
            return false;
        }
    }
    // Loads the symbols from a PDB the host located elsewhere (a search path or a symbol server)
    public bool TryLoadSymbols(string pdbPath) {
        if (HasSymbols || peReader == null || codeViewEntry.DataSize == 0)
            return false;
        return TryLoadPdbFile(peReader, pdbPath);
    }

    // The symbols of a module with an image: those of a dynamic module do not exist
    private void LoadSymbols(PEReader peReader, string? assemblyPath) {
        var embeddedPdbEntry = default(DebugDirectoryEntry);
        foreach (var entry in peReader.ReadDebugDirectory()) {
            if (entry.Type == DebugDirectoryEntryType.CodeView && entry.MinorVersion == PortableCodeViewVersionMagic)
                codeViewEntry = entry;
            else if (entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb)
                embeddedPdbEntry = entry;
        }

        if (codeViewEntry.DataSize != 0 && TryLoadReferencedPdbFile(peReader, assemblyPath))
            return;
        if (embeddedPdbEntry.DataSize != 0)
            TryLoadEmbeddedPdb(peReader, embeddedPdbEntry);
    }
    // The PDB is expected next to the assembly, wherever it was built
    private bool TryLoadReferencedPdbFile(PEReader peReader, string? assemblyPath) {
        try {
            var pdbPath = peReader.ReadCodeViewDebugDirectoryData(codeViewEntry).Path;
            var assemblyDirectory = Path.GetDirectoryName(assemblyPath);
            if (assemblyDirectory != null)
                pdbPath = Path.Combine(assemblyDirectory, Path.GetFileName(pdbPath));
            return TryLoadPdbFile(peReader, pdbPath);
        }
        catch {
            return false;
        }
    }
    private bool TryLoadPdbFile(PEReader peReader, string pdbPath) {
        MetadataReaderProvider? provider = null;
        try {
            if (!File.Exists(pdbPath))
                return false;

            var codeViewData = peReader.ReadCodeViewDebugDirectoryData(codeViewEntry);
            // Read whole and closed: the user rebuilds the project while the session goes on
            provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(pdbPath), MetadataStreamOptions.PrefetchMetadata);
            var reader = provider.GetMetadataReader();
            var pdbId = new BlobContentId(reader.DebugMetadataHeader!.Id);
            var expectedId = new BlobContentId(codeViewData.Guid, codeViewEntry.Stamp);
            if (codeViewData.Age != 1 || pdbId != expectedId) {
                provider.Dispose();
                return false;
            }

            pdbProvider = provider;
            PdbMetadataReader = reader;
            SymbolFilePath = pdbPath;
            return true;
        }
        catch {
            provider?.Dispose();
            return false;
        }
    }
    private bool TryLoadEmbeddedPdb(PEReader peReader, DebugDirectoryEntry embeddedPdbEntry) {
        try {
            var provider = peReader.ReadEmbeddedPortablePdbDebugDirectoryData(embeddedPdbEntry);
            pdbProvider = provider;
            PdbMetadataReader = provider.GetMetadataReader();
            return true;
        }
        catch {
            return false;
        }
    }

    private SourceLocation CreateLocation(MetadataReader reader, DocumentHandle documentHandle, SequencePoint point) {
        var document = reader.GetDocument(documentHandle);
        var documentPath = reader.GetString(document.Name);
        var location = new SourceLocation(documentPath, point.StartLine, point.StartColumn, point.EndLine, point.EndColumn);
        location.SourceLink = GetSourceLink(documentPath);
        return location;
    }
    private SourceLinkMap? ReadSourceLinkMap() {
        var reader = PdbMetadataReader;
        if (reader == null)
            return null;

        foreach (var handle in reader.GetCustomDebugInformation(EntityHandle.ModuleDefinition)) {
            var debugInformation = reader.GetCustomDebugInformation(handle);
            if (reader.GetGuid(debugInformation.Kind) != sourceLinkGuid)
                continue;
            return SourceLinkMap.TryParse(Encoding.UTF8.GetString(reader.GetBlobBytes(debugInformation.Value)));
        }
        return null;
    }

    // The document whose map-translated path is the file's, else an equally named one (a PDB built from a location
    // the map does not cover). With 'requireExactSource' it must hold the file's content by the PDB's hash: a
    // differing one is passed over (the file was edited since the build, or another project has one of the same
    // name) and reported through 'sourceMismatch' when nothing else matches
    private static DocumentHandle FindDocument(MetadataReader reader, string filePath, SourceFileMapper sourceFileMapper, bool requireExactSource, out DocumentMatchKind matchKind, out bool sourceMismatch) {
        var normalizedPath = filePath.NormalizePathSeparators();
        var fileName = Path.GetFileName(normalizedPath);
        var match = default(DocumentHandle);
        matchKind = DocumentMatchKind.Name;
        sourceMismatch = false;
        foreach (var handle in reader.Documents) {
            var documentName = reader.GetString(reader.GetDocument(handle).Name);
            var documentPath = sourceFileMapper.ToLocalPath(documentName).NormalizePathSeparators();
            DocumentMatchKind kind;
            if (string.Equals(documentPath, normalizedPath, ExactPathComparison))
                kind = DocumentMatchKind.Path;
            else if (string.Equals(Path.GetFileName(documentPath), fileName, StringComparison.OrdinalIgnoreCase))
                kind = DocumentMatchKind.Name;
            else
                continue;
            if (requireExactSource && !HoldsFileContent(reader, handle, filePath, kind)) {
                sourceMismatch = true;
                continue;
            }
            // The document matched by path is the file itself, a name match stands in until one is found
            if (match.IsNil || kind == DocumentMatchKind.Path) {
                match = handle;
                matchKind = kind;
            }
            if (kind == DocumentMatchKind.Path)
                break;
        }
        sourceMismatch &= match.IsNil;
        return match;
    }
    // A document without a hash, or with one of an algorithm unknown here, or a file that is not there (the client
    // sees it through Source Link) cannot be told apart: that passes when it is the file's own path, a merely
    // equally named one does not
    private static bool HoldsFileContent(MetadataReader reader, DocumentHandle handle, string filePath, DocumentMatchKind kind) {
        try {
            var document = reader.GetDocument(handle);
            var documentHash = reader.GetBlobBytes(document.Hash);
            var algorithmGuid = reader.GetGuid(document.HashAlgorithm);
            if (documentHash.Length == 0 || (algorithmGuid != sha256AlgorithmGuid && algorithmGuid != sha1AlgorithmGuid) || !File.Exists(filePath))
                return kind == DocumentMatchKind.Path;

            using var stream = File.OpenRead(filePath);
            byte[] fileHash;
            if (algorithmGuid == sha256AlgorithmGuid)
                fileHash = SHA256.HashData(stream);
#pragma warning disable CA5350 // The checksum algorithm is chosen by the compiler that produced the PDB
            else
                fileHash = SHA1.HashData(stream);
#pragma warning restore CA5350
            return fileHash.AsSpan().SequenceEqual(documentHash);
        }
        catch {
            return false;
        }
    }
}
