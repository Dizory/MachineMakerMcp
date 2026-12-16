using System.Reflection;

namespace MachineMakerMcp;

// Each isolated worker hosts exactly one MachineCore instance and one service registry.
internal sealed class MachineCoreHost
{
    internal const string Model = "Assets.Scripts.Model.";
    internal const string Scheme = "Assets.Scripts.Serialization.MachineScheme.";
    private readonly string cam;
    private readonly Assembly core;
    internal Assembly Math { get; }
    internal string? EditorVersion { get; }
    internal string? VerifiedCoreSha256 { get; }
    internal dynamic Assembly { get; set; } = null!;
    internal dynamic Load { get; set; } = null!;
    internal dynamic Save { get; set; } = null!;
    internal dynamic Mechanism { get; set; } = null!;

    internal static string CamPath()
    {
        string cam = Environment.GetEnvironmentVariable("MM_CAM_EXE") ?? "";
        if (!Path.IsPathFullyQualified(cam) || !File.Exists(cam) ||
            !Path.GetFileName(cam).Equals("sc.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("CAM_PATH_REQUIRED");
        return cam;
    }

    internal MachineCoreHost(string cam)
    {
        this.cam = cam;
        var managed = Path.Combine(MachineTools.Root, "MachineMaker_Data", "Managed");
        // Keep the installed file stable across LoadFrom and the digest check.
        using var file = File.OpenRead(Path.Combine(managed, "MachineCore.dll"));
        core = System.Reflection.Assembly.LoadFrom(file.Name);
        EditorVersion = EditorBuild.Identify(MachineTools.Root, core.Location, out var verifiedCore);
        VerifiedCoreSha256 = verifiedCore;
        Math = System.Reflection.Assembly.LoadFrom(Path.Combine(managed, "MachineCore.Math.dll"));
    }

    internal Type Core(string name) => core.GetType(name, true)!;
    internal void RegisterBrandMapping()
    {
        // ReadBaseMatrix also asks for the default TCP convention on static objects.
        // Unity normally supplies this resource when it initializes the editor.
        const string key = "BrandMapping";
        const string digest = "9d1c3ba24935f1bdcdf8f5c7a42d30d70e0f80dacb3faa10cb2297cfe06525e0";
        string text = MillingResources.LoadPinnedTexts(MachineTools.Root,
            new Dictionary<string, string> { [key] = digest })[key];
        Core("MachineCore.Helpers.Transformations.TcpTransforms").GetProperty("BrandMappingSource")!
            .SetValue(null, (Func<string>)(() => text));
    }

    internal dynamic New(string name) => Activator.CreateInstance(Core(Model + name))!;

    internal object Proxy(string name)
    {
        var proxy = DispatchProxy.Create(Core(name), typeof(Services));
        ((Services)proxy).State = this;
        return proxy;
    }

    internal void Register(string name) => Core(name).GetMethod("SetInstance")!.Invoke(null, [Proxy(name)]);

    internal static dynamic? Child(Type ext, object collection, string key, string method)
    {
        var getter = ext.GetMethods().Single(m => m.Name == method &&
            m.GetParameters().Length == 3 && m.GetParameters()[2].IsOptional);
        return getter.Invoke(null, [collection, key, null]);
    }

    internal static object GetSchema(Type ext, object collection) =>
        Child(ext, collection, "Schema", "GetChildByType") ??
        Child(ext, collection, "Schema", "GetChildById") ?? throw new InvalidDataException("NO_SCHEMA");

    internal static dynamic Call(Type type, string method, params object?[] args) =>
        type.InvokeMember(method, BindingFlags.InvokeMethod | BindingFlags.Static | BindingFlags.Public,
            null, null, args)!;

    public class Services : DispatchProxy
    {
        internal MachineCoreHost State = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "GetCAMExeFilePath" => State.cam,
            "get_Assembly" => State.Assembly,
            "get_LoadSession" => State.Load,
            "get_SaveSession" => State.Save,
            "get_Mechanism" => State.Mechanism,
            "Message" or "Error" or "Warning" => null,
            "IsLocalizableTableKey" => false,
            "Generate" => Guid.NewGuid().ToString(args![0] is true ? "N" : "D"),
            "GetEnglishStringValue" => args![0]?.ToString(),
            _ => throw new NotSupportedException(method?.Name)
        };
    }
}
