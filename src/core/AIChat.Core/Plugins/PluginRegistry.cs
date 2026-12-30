using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using AIChat.Core.Contracts;
using AIChat.Core.Util;

namespace AIChat.Core.Plugins;

public enum PortKind { Client, Model, Tool }

/// <summary>端口配置项的中文说明（随端口包内的 .schema.json 文件分发，主程序零绑定）。</summary>
public sealed record PortFieldInfo(string Label, string Desc);

/// <summary>一个已加载的端口条目。</summary>
public sealed class PortEntry
{
    public PortKind Kind { get; init; }
    public string Id { get; init; } = "";
    public string AssemblyFile { get; init; } = "";
    public string ConfigFile { get; init; } = "";
    public JsonObject Config { get; set; } = new();
    public bool IsConnected { get; set; }
    public object Instance { get; init; } = null!;
    public string? Version { get; init; }
    /// <summary>服务端端口最大并发请求数（来自端口配置 performance.max_concurrent_requests）。</summary>
    public int MaxConcurrent { get; set; } = 10;
    /// <summary>端口配置字段说明（dotted 路径 → 名称/描述；来自 <配置名>.schema.json，可缺省）。</summary>
    public Dictionary<string, PortFieldInfo>? ConfigSchema { get; set; }

    public IClient? AsClient => Instance as IClient;
    public IModel? AsModel => Instance as IModel;
    public ITool? AsTool => Instance as ITool;
}

/// <summary>
/// 端口注册表：扫描 ports/{clients,models,tools}/ 下的端口 DLL 并加载。
/// 启用/禁用通过文件名后缀 .disabled 实现（重命名即可，无需删除）。
/// </summary>
public sealed class PluginRegistry
{
    public List<PortEntry> Clients { get; } = new();
    public List<PortEntry> Models { get; } = new();
    public List<PortEntry> Tools { get; } = new();

    /// <summary>主程式内置工具（Agent 核心能力：不随端口分发、始终可用；与 Harness 内置工具同构）。
    /// config 建议 {"enabled": true}（全局启用）；无配置文件 = 会话级禁用不做持久化。</summary>
    public void RegisterBuiltinTool(ITool tool, JsonObject? config = null)
    {
        Tools.Add(new PortEntry
        {
            Kind = PortKind.Tool,
            Id = tool.Name,
            AssemblyFile = "(内置)",
            ConfigFile = "",
            Config = config ?? new JsonObject { ["enabled"] = true },
            Instance = tool,
        });
    }

    public IEnumerable<PortEntry> All()
    {
        foreach (var e in Clients) yield return e;
        foreach (var e in Models) yield return e;
        foreach (var e in Tools) yield return e;
    }

    public static string DirFor(PortKind kind, string portsDir) => kind switch
    {
        PortKind.Client => Path.Combine(portsDir, "clients"),
        PortKind.Model => Path.Combine(portsDir, "models"),
        _ => Path.Combine(portsDir, "tools"),
    };

    /// <summary>端口加载上下文：可卸载（collectible），卸载后释放 DLL 文件锁，
    /// 使端口文件可被删除/重命名；AIChat.Core 等宿主程序集回退默认上下文保证类型同一性。</summary>
    private sealed class PortLoadContext : AssemblyLoadContext
    {
        private readonly string _dir;

        public PortLoadContext(string dir) : base($"Port:{Path.GetFileName(dir)}", isCollectible: true)
        {
            _dir = dir;
        }

        protected override Assembly? Load(AssemblyName name)
        {
            // 宿主已加载的程序集（AIChat.Core 等）直接复用默认上下文
            foreach (var asm in Default.Assemblies)
            {
                if (asm.GetName().Name == name.Name) return asm;
            }
            var path = Path.Combine(_dir, name.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }

    /// <summary>所有端口加载上下文（用于统一卸载）。</summary>
    private readonly List<AssemblyLoadContext> _contexts = new();

    /// <summary>卸载全部端口并清空注册表，释放 DLL 文件锁（删除/重命名/重载前调用）。</summary>
    public void UnloadAll()
    {
        foreach (var ctx in _contexts)
        {
            try { ctx.Unload(); } catch { }
        }
        _contexts.Clear();
        Clients.Clear();
        Models.Clear();
        Tools.Clear();
    }

    /// <summary>扫描并重新加载全部端口（会先卸载旧端口释放文件锁）。</summary>
    public void Rescan(string portsDir, ILogSink log)
    {
        UnloadAll();

        foreach (var kind in new[] { PortKind.Client, PortKind.Model, PortKind.Tool })
        {
            var dir = DirFor(kind, portsDir);
            Directory.CreateDirectory(dir);
            foreach (var dll in Directory.GetFiles(dir, "*.dll")
                         .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    LoadAssembly(dll, kind, log);
                }
                catch (System.BadImageFormatException)
                {
                    // 原生库（如 RAG 包携带的 onnxruntime.dll）不是 .NET 程序集，静默跳过
                    log.Debug($"跳过非托管文件（非 .NET 程序集）: {Path.GetFileName(dll)}");
                }
                catch (Exception ex)
                {
                    log.Error($"端口加载失败 {Path.GetFileName(dll)}: {ex.Message}");
                }
            }
        }
        log.Info($"端口扫描完成：客户端 {Clients.Count} / 服务端 {Models.Count} / 工具 {Tools.Count}");
    }

    private void LoadAssembly(string dllPath, PortKind kind, ILogSink log)
    {
        // 每个端口程序集使用独立的可卸载加载上下文（避免 DLL 文件被锁无法删除）
        var context = new PortLoadContext(Path.GetDirectoryName(dllPath)!);
        _contexts.Add(context);
        var asm = context.LoadFromAssemblyPath(dllPath);
        var version = asm.GetName().Version?.ToString(3);
        var configFile = Path.ChangeExtension(dllPath, ".json");
        var config = JsonFile.LoadOrCreateObject(configFile, () => new JsonObject());
        var schema = LoadSchema(Path.ChangeExtension(dllPath, ".schema.json"), log);

        switch (kind)
        {
            case PortKind.Client:
                foreach (var type in asm.GetTypes()
                             .Where(t => typeof(IClient).IsAssignableFrom(t) && !t.IsAbstract))
                {
                    if (Activator.CreateInstance(type) is not IClient instance) continue;
                    SeedConfigDefaults(ref config, configFile, instance, log);
                    Clients.Add(new PortEntry
                    {
                        Kind = kind, Id = instance.Id, AssemblyFile = dllPath,
                        ConfigFile = configFile, Config = config, ConfigSchema = schema,
                        Instance = instance, Version = version,
                    });
                    log.Info($"已加载客户端端口: {instance.Id} ({Path.GetFileName(dllPath)})");
                }
                break;

            case PortKind.Model:
                foreach (var type in asm.GetTypes()
                             .Where(t => typeof(IModel).IsAssignableFrom(t) && !t.IsAbstract))
                {
                    if (Activator.CreateInstance(type) is not IModel instance) continue;
                    SeedConfigDefaults(ref config, configFile, instance, log);
                    Models.Add(new PortEntry
                    {
                        Kind = kind, Id = instance.Id, AssemblyFile = dllPath,
                        ConfigFile = configFile, Config = config, ConfigSchema = schema,
                        Instance = instance, Version = version,
                        MaxConcurrent = config["performance"]?["max_concurrent_requests"]?.GetValue<int>() ?? 10,
                    });
                    log.Info($"已加载服务端端口: {instance.Id} ({Path.GetFileName(dllPath)})");
                }
                break;

            default:
                var toolTypes = asm.GetTypes()
                    .Where(t => typeof(ITool).IsAssignableFrom(t) && !t.IsAbstract).ToList();
                foreach (var type in toolTypes)
                {
                    if (Activator.CreateInstance(type) is not ITool instance) continue;
                    SeedConfigDefaults(ref config, configFile, instance, log);
                    Tools.Add(new PortEntry
                    {
                        Kind = kind, Id = instance.Name, AssemblyFile = dllPath,
                        ConfigFile = configFile, Config = config, ConfigSchema = schema,
                        Instance = instance, Version = version,
                    });
                    log.Info($"已加载工具端口: {instance.Name}");
                }
                // 工具配置文件播种权限字段（双重权限模型）：
                // enabled=true → 所有会话；enabled=false → 仅 chats 列表中的会话。
                // 默认取工具定义的 Enabled；缺失时补齐并写回配置文件。
                if (toolTypes.Count > 0)
                {
                    var firstEnabled = toolTypes
                        .Select(t => (Activator.CreateInstance(t) as ITool)?.Definition.Enabled ?? true)
                        .FirstOrDefault();
                    var changed = false;
                    if (config["enabled"] == null)
                    {
                        config["enabled"] = firstEnabled;
                        changed = true;
                    }
                    if (config["chats"] == null)
                    {
                        config["chats"] = new JsonArray();
                        changed = true;
                    }
                    if (changed)
                    {
                        JsonFile.SaveObject(configFile, config);
                        log.Info($"已为工具端口生成权限配置: {Path.GetFileName(configFile)} (enabled={config["enabled"]})");
                    }
                }
                break;
        }
    }

    // ---------------- 端口配置默认值播种（随端口声明，主程序零绑定） ----------------

    /// <summary>
    /// 端口声明了 IConfigDefaults 时，把缺失的配置键补齐并写回配置文件
    /// （用户已有值永远优先），使设置页能展示全部配置项。
    /// </summary>
    private static void SeedConfigDefaults(ref JsonObject config, string configFile, object instance, ILogSink log)
    {
        if (instance is not IConfigDefaults withDefaults || withDefaults.ConfigDefaults.Count == 0) return;
        try
        {
            var merged = JsonFile.DeepMerge(withDefaults.ConfigDefaults, config);
            if (merged.ToJsonString() != config.ToJsonString())
            {
                JsonFile.SaveObject(configFile, merged);
                config = merged;
                log.Info($"已为端口配置补齐默认项: {Path.GetFileName(configFile)}");
            }
        }
        catch (Exception ex)
        {
            log.Warn($"端口配置默认项补齐失败 {Path.GetFileName(configFile)}: {ex.Message}");
        }
    }

    // ---------------- 端口配置说明 schema（随端口包分发，主程序零绑定） ----------------

    /// <summary>
    /// 加载 <配置名>.schema.json：{"fields": {"dotted.key": {"label": "...", "desc": "..."}}}。
    /// 文件随端口包分发；不存在时返回 null（界面用通用兜底说明）。
    /// </summary>
    public static Dictionary<string, PortFieldInfo>? LoadSchema(string schemaFile, ILogSink? log = null)
    {
        try
        {
            if (!File.Exists(schemaFile))
            {
                log?.Debug($"端口未附带说明文件: {Path.GetFileName(schemaFile)}（界面将使用兜底说明）");
                return null;
            }
            if (JsonNode.Parse(File.ReadAllText(schemaFile)) is not JsonObject root
                || root["fields"] is not JsonObject fields)
            {
                log?.Warn($"端口配置说明文件格式错误（缺少 fields 对象）: {Path.GetFileName(schemaFile)}");
                return null;
            }
            var map = new Dictionary<string, PortFieldInfo>();
            foreach (var (key, value) in fields)
            {
                if (value is not JsonObject info) continue;
                map[key] = new PortFieldInfo(
                    info["label"]?.GetValue<string>() ?? key.Split('.').Last(),
                    info["desc"]?.GetValue<string>() ?? "");
            }
            if (map.Count > 0)
                log?.Info($"端口配置说明已加载: {Path.GetFileName(schemaFile)}（{map.Count} 个字段说明）");
            return map.Count > 0 ? map : null;
        }
        catch (Exception ex)
        {
            log?.Warn($"端口配置说明文件读取失败 {Path.GetFileName(schemaFile)}: {ex.Message}");
            return null;
        }
    }

    // ---------------- 端口文件管理（供界面调用） ----------------

    /// <summary>安装端口包：复制 dll（及同名 json）到对应目录。支持 zip 解压。</summary>
    public static (int count, string message) InstallPackage(string packagePath, PortKind kind, string portsDir)
    {
        var targetDir = DirFor(kind, portsDir);
        Directory.CreateDirectory(targetDir);
        int count = 0;

        if (packagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                System.IO.Compression.ZipFile.ExtractToDirectory(packagePath, targetDir, true);
                count = Directory.GetFiles(targetDir, "*.dll").Length;
            }
            catch (Exception ex)
            {
                return (0, $"解压失败: {ex.Message}");
            }
            return (count, $"已解压安装到 {targetDir}");
        }

        if (packagePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var dest = Path.Combine(targetDir, Path.GetFileName(packagePath));
            File.Copy(packagePath, dest, true);
            var config = Path.ChangeExtension(packagePath, ".json");
            if (File.Exists(config))
            {
                File.Copy(config, Path.ChangeExtension(dest, ".json"), true);
            }
            return (1, $"已安装 {Path.GetFileName(packagePath)}");
        }

        return (0, "仅支持 .dll 或 .zip 端口包");
    }

    public static string SetEnabled(string assemblyFile, bool enabled)
    {
        if (enabled)
        {
            if (!assemblyFile.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) return assemblyFile;
            var target = assemblyFile[..^".disabled".Length];
            File.Move(assemblyFile, target);
            return target;
        }
        if (assemblyFile.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) return assemblyFile;
        var disabled = assemblyFile + ".disabled";
        File.Move(assemblyFile, disabled);
        return disabled;
    }

    public static void DeletePort(string assemblyFile)
    {
        // 卸载后文件锁由 GC 后台线程异步释放：强制 GC + 重试删除，确保可靠
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (File.Exists(assemblyFile)) File.Delete(assemblyFile);
                break;
            }
            catch (UnauthorizedAccessException)
            {
                if (attempt >= 9) throw;
                ForceUnloadRelease();
            }
            catch (IOException)
            {
                if (attempt >= 9) throw;
                ForceUnloadRelease();
            }
        }
        var config = Path.ChangeExtension(assemblyFile, ".json");
        if (File.Exists(config))
        {
            try { File.Delete(config); } catch { }
        }
        // 端口私有数据文件夹约定：&lt;端口名&gt;_data（RAG 存档等）。
        // 删除端口时连带删除其数据，用户无需到其它页面清理。
        var stem = Path.GetFileNameWithoutExtension(assemblyFile);
        var dataDir = Path.Combine(Path.GetDirectoryName(assemblyFile)!, stem + "_data");
        if (Directory.Exists(dataDir))
        {
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    /// <summary>触发 GC 完成可卸载上下文的清理，加速 DLL 文件锁释放。</summary>
    private static void ForceUnloadRelease()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(150);
        }
    }
}
