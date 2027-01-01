using Autodesk.Revit.DB;
using MetroCIM.Models;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;

namespace MetroCIM.Services;

public sealed class IfcExporter
{
    public const string MissingExporterMessage =
        "Revit's IFC exporter was not found. Install or repair the Revit IFC add-in, then use File > Export > IFC once so its setups are available.";

    private readonly IReadOnlyList<(string Name, object Config)> _setups;

    private IfcExporter(IReadOnlyList<(string Name, object Config)> setups)
    {
        _setups = setups;
    }

    public IReadOnlyList<string> SetupNames => _setups.Select(s => s.Name).ToList();

    public static bool TryCreate(Document document, out IfcExporter exporter, out string error)
    {
        exporter = null!;
        error = MissingExporterMessage;

        Assembly? assembly;
        try
        {
            assembly = FindIfcUiAssembly(document);
        }
        catch (Exception ex)
        {
            error = $"Revit's IFC exporter could not be loaded.\n{ex.Message}";
            return false;
        }

        if (assembly is null)
        {
            error = "Revit's IFC exporter was not found next to Revit.exe.\nExpected:\n" +
                    string.Join("\n", CandidateDllPaths(document));
            return false;
        }

        if (!TryFindSetupTypes(document, assembly, out Type mapType, out Type configType, out Assembly setupAssembly))
        {
            error = $"Revit's IFC exporter loaded ({assembly.GetName().Name}) but setup types were not found.";
            return false;
        }

        SetStaticProperty(FindType(assembly, "IFCCommandOverrideApplication"), "TheDocument", document);
        SetStaticProperty(FindType(setupAssembly, "IFCCommandOverrideApplication"), "TheDocument", document);

        object? map;
        try
        {
            map = CreateMap(mapType, document);
        }
        catch (Exception ex)
        {
            error = $"Could not create the IFC setup list.\n{ex.Message}";
            return false;
        }

        if (map is null)
            return false;

        object? inSession = Invoke(configType, "GetInSession", null, []);
        if (inSession is not null)
            Invoke(mapType, "AddOrReplace", map, [inSession]);

        Invoke(mapType, "AddBuiltInConfigurations", map, []);

        object? lastSelected = null;
        try
        {
            lastSelected = GetStaticProperty(FindType(assembly, "IFCExport"), "LastSelectedConfig")
                           ?? GetStaticProperty(FindType(setupAssembly, "IFCExport"), "LastSelectedConfig");
        }
        catch (Exception)
        {
        }

        AddSavedConfigurations(mapType, map, document, lastSelected);
        List<(string Name, object Config)> setups = CollectSetups(map);

        if (setups.Count == 0)
        {
            error = "No Revit IFC setups were found.";
            return false;
        }

        exporter = new IfcExporter(setups);
        error = string.Empty;
        return true;
    }

    public IfcExportOutcome Export(
        Document document,
        View view,
        string path,
        string setupName,
        Action<string>? status = null)
    {
        object config = _setups.First(s => s.Name == setupName).Config;
        ElementId activeViewId = view.Id;
        SetActiveViewId(config, GetBool(config, "UseActiveViewGeometry") ? activeViewId : ElementId.InvalidElementId);

        var options = new IFCExportOptions();
        if (!ApplyOptions(config, document, options, activeViewId))
        {
            return IfcExportOutcome.Failed(
                setupName,
                "The selected IFC setup could not be applied to Revit's IFC export options.");
        }

        return WriteIfc(document, view, path, setupName, options, status);
    }

    public static IfcExportOutcome ExportVisibleView(
        Document document,
        View view,
        string path,
        Action<string>? status = null)
    {
        const string setupName = "IFC4 Reference View";
        var options = new IFCExportOptions
        {
            FileVersion = IFCVersion.IFC4RV,
            FilterViewId = ElementId.InvalidElementId,
            ExportBaseQuantities = true
        };
        options.AddOption("VisibleElementsOfCurrentView", "true");
        options.AddOption("UseActiveViewGeometry", "true");
        options.AddOption("ExportRoomsInView", "true");
        return WriteIfc(document, view, path, setupName, options, status);
    }

    private static IfcExportOutcome WriteIfc(
        Document document,
        View view,
        string path,
        string setupName,
        IFCExportOptions options,
        Action<string>? status)
    {
        string? shortCurveError = null;
        NormalizeOptions(options, view, path);
        foreach (double tessellation in ShortCurve.TessellationAttempts)
        {
            status?.Invoke(shortCurveError is null
                ? "Exporting IFC" + Environment.NewLine + setupName
                : "Exporting IFC" + Environment.NewLine + setupName + Environment.NewLine + "Retrying at lower detail");
            options.AddOption("TessellationLevelOfDetail", ShortCurve.FormatTessellation(tessellation));
            IfcExportOutcome outcome = WriteIfcAttempt(document, view, path, setupName, options);
            if (outcome.Success)
            {
                return tessellation < ShortCurve.PreferredTessellation
                    ? outcome with { Notice = ShortCurve.LowerDetailNote(tessellation) }
                    : outcome;
            }

            if (!ShortCurve.IsExportFailure(outcome.Error))
                return outcome;

            shortCurveError = outcome.Error;
            DeletePartialExport(path);
        }

        return IfcExportOutcome.Failed(
            setupName,
            "A curve in the model is shorter than Revit's tolerance (about 1/32 inch). " +
            "High detail and the lower fallbacks were rejected.\n" +
            shortCurveError);
    }

    private static IfcExportOutcome WriteIfcAttempt(
        Document document,
        View view,
        string path,
        string setupName,
        IFCExportOptions options)
    {
        string folder = Path.GetDirectoryName(path)!;
        string name = IfcExportPath.ExportName(path);
        Directory.CreateDirectory(folder);

        using var transaction = new Transaction(document, "Export IFC");
        FailureHandlingOptions failure = transaction.GetFailureHandlingOptions();
        failure.SetClearAfterRollback(false);
        transaction.SetFailureHandlingOptions(failure);
        transaction.Start();

        bool appliedAppearance = false;
        Dictionary<string, ResolvedAppearance> colorsByIfcGuid = [];
        bool exported;
        try
        {
            FittingDetailSnapshot detail = UseFineFittingDetail(view);
            ExportProxySet trayProxies = view is View3D view3D
                ? CableTrayFittingProxies.Add(document, view3D, colorsByIfcGuid)
                : new ExportProxySet([], [], []);
            ExportProxySet flowProxies = view is View3D flowView
                ? FlowFittingProxies.Add(document, flowView, colorsByIfcGuid)
                : new ExportProxySet([], [], []);
            colorsByIfcGuid = MergeColors(colorsByIfcGuid, IfcAppearanceApplier.Apply(document, view));
            CableTrayFittingProxies.ApplyColors(document, view, trayProxies);
            CableTrayFittingProxies.ApplyColors(document, view, flowProxies);
            appliedAppearance = colorsByIfcGuid.Count > 0;
            List<(ElementId Id, bool WasHidden)> lightSourcesHidden = HideLightSources(view);
            try
            {
                exported = document.Export(folder, name, options);
                if (IfcExportPath.IsEmpty(IfcExportPath.FindWrittenFile(path)))
                    exported = document.Export(folder, Path.GetFileName(path), options);
                if (IfcExportPath.IsEmpty(IfcExportPath.FindWrittenFile(path)) &&
                    options.FilterViewId != ElementId.InvalidElementId)
                {
                    ClearViewFilter(options);
                    exported = document.Export(folder, name, options);
                }
            }
            finally
            {
                CableTrayFittingProxies.Remove(document, view, trayProxies);
                FlowFittingProxies.Remove(document, view, flowProxies);
                RestoreFittingDetail(view, detail);
                RestoreLightSources(view, lightSourcesHidden);
            }

            IfcAppearanceApplier.HarvestStoredGuids(document, view, colorsByIfcGuid);
            foreach ((ElementId shapeId, ResolvedAppearance appearance) in trayProxies.Appearances.Concat(flowProxies.Appearances))
            {
                if (document.GetElement(shapeId) is Element shape)
                    IfcAppearanceApplier.Index(colorsByIfcGuid, shape, appearance);
            }
        }
        catch (Exception ex)
        {
            if (transaction.GetStatus() == TransactionStatus.Started)
                transaction.RollBack();
            return IfcExportOutcome.Failed(setupName, ex.Message);
        }

        string? written = IfcExportPath.FindWrittenFile(path);
        string? snapshot = null;
        if (!IfcExportPath.IsEmpty(written))
        {
            snapshot = Path.Combine(folder, name + ".metro-cim-ifc.tmp");
            try
            {
                File.Copy(written, snapshot, overwrite: true);
            }
            catch (IOException)
            {
                snapshot = null;
            }
        }

        if (exported && !appliedAppearance)
            transaction.Commit();
        else
            transaction.RollBack();

        try
        {
            if (snapshot is not null && File.Exists(snapshot))
            {
                File.Copy(snapshot, path, overwrite: true);
                TryDelete(snapshot);
            }
            else if (!IfcExportPath.IsEmpty(written) &&
                     !string.Equals(written, path, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(written, path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            return IfcExportOutcome.Failed(setupName, ex.Message);
        }

        if (!exported)
            return IfcExportOutcome.Failed(setupName, "Revit did not write the IFC file.");

        if (IfcExportPath.IsEmpty(path))
        {
            return IfcExportOutcome.Failed(
                setupName,
                "Revit created an empty IFC file. Close this add-in dialog and use File > Export > IFC with the same setup to confirm the exporter, then try MetroCIM again.");
        }

        try
        {
            IfcColorPatcher.Apply(path, colorsByIfcGuid);
            IfcDeviceConeStripper.Apply(path);
        }
        catch (Exception ex)
        {
            return IfcExportOutcome.Failed(setupName, "IFC was written but pipe colors could not be applied.\n" + ex.Message);
        }

        return IfcExportOutcome.Succeeded(setupName, path);
    }

    private static Dictionary<string, ResolvedAppearance> MergeColors(
        Dictionary<string, ResolvedAppearance> first,
        Dictionary<string, ResolvedAppearance> second)
    {
        foreach ((string key, ResolvedAppearance appearance) in second)
            first[key] = appearance;
        return first;
    }

    private static List<(ElementId Id, bool WasHidden)> HideLightSources(View view)
    {
        var hidden = new List<(ElementId Id, bool WasHidden)>();
        foreach (Category category in view.Document.Settings.Categories)
        {
            HideLightSourceCategory(view, category, hidden);
            try
            {
                foreach (Category sub in category.SubCategories)
                    HideLightSourceCategory(view, sub, hidden);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
            }
        }

        return hidden;
    }

    private static void HideLightSourceCategory(
        View view,
        Category category,
        List<(ElementId Id, bool WasHidden)> hidden)
    {
        if (!GeometryBuilder.IsLightSourceCategory(category))
            return;

        try
        {
            if (!view.CanCategoryBeHidden(category.Id))
                return;

            bool wasHidden = view.GetCategoryHidden(category.Id);
            if (!wasHidden)
                view.SetCategoryHidden(category.Id, true);
            hidden.Add((category.Id, wasHidden));
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
        }
    }

    private readonly record struct FittingDetailSnapshot(
        IList<ElementId>? TemplateParameters,
        ViewDetailLevel? DetailLevel,
        IReadOnlyList<(ElementId Id, OverrideGraphicSettings Settings)> Overrides);

    private static FittingDetailSnapshot UseFineFittingDetail(View view)
    {
        IList<ElementId>? templateParameters = null;
        ViewDetailLevel? detailLevel = null;
        var saved = new List<(ElementId Id, OverrideGraphicSettings Settings)>();
        try
        {
            if (view.ViewTemplateId != ElementId.InvalidElementId)
            {
                templateParameters = view.GetNonControlledTemplateParameterIds().ToList();
                ElementId[] needed =
                [
                    new ElementId(BuiltInParameter.VIS_GRAPHICS_MODEL),
                    new ElementId(BuiltInParameter.VIEW_DETAIL_LEVEL)
                ];
                var missing = needed
                    .Where(id => !templateParameters.Any(existing => existing.Value == id.Value))
                    .ToList();
                if (missing.Count > 0)
                {
                    var next = new List<ElementId>(templateParameters);
                    next.AddRange(missing);
                    view.SetNonControlledTemplateParameterIds(next);
                }
                else
                {
                    templateParameters = null;
                }
            }

            try
            {
                detailLevel = view.DetailLevel;
                if (detailLevel != ViewDetailLevel.Fine)
                    view.DetailLevel = ViewDetailLevel.Fine;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                detailLevel = null;
            }

            foreach (BuiltInCategory category in MepModelElements.IfcSolidCategories)
            {
                Category? cat = Category.GetCategory(view.Document, category);
                if (cat is null)
                    continue;

                OverrideGraphicSettings current = view.GetCategoryOverrides(cat.Id);
                saved.Add((cat.Id, current));
                var updated = new OverrideGraphicSettings(current);
                updated.SetDetailLevel(ViewDetailLevel.Fine);
                view.SetCategoryOverrides(cat.Id, updated);
            }

            view.Document.Regenerate();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
        }

        return new FittingDetailSnapshot(templateParameters, detailLevel, saved);
    }

    private static void RestoreFittingDetail(View view, FittingDetailSnapshot snapshot)
    {
        try
        {
            foreach ((ElementId id, OverrideGraphicSettings settings) in snapshot.Overrides)
                view.SetCategoryOverrides(id, settings);
            if (snapshot.DetailLevel is ViewDetailLevel detailLevel && detailLevel != ViewDetailLevel.Fine)
                view.DetailLevel = detailLevel;
            if (snapshot.TemplateParameters is not null)
                view.SetNonControlledTemplateParameterIds(snapshot.TemplateParameters);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
        }
    }

    private static void RestoreLightSources(View view, List<(ElementId Id, bool WasHidden)> hidden)
    {
        foreach ((ElementId id, bool wasHidden) in hidden)
        {
            try
            {
                view.SetCategoryHidden(id, wasHidden);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
            }
        }
    }

    private static void NormalizeOptions(IFCExportOptions options, View view, string path)
    {
        if ((int)options.FileVersion == 0)
            options.FileVersion = IFCVersion.IFC4RV;

        options.AddOption("ActiveViewId", view.Id.Value.ToString());
        options.AddOption("VisibleElementsOfCurrentView", "true");
        options.AddOption("ExportSolidModelRep", "true");
        options.AddOption("IFCFileType", IfcExportPath.FileTypeOption(path));

        try
        {
            if (!string.IsNullOrWhiteSpace(options.FamilyMappingFile) &&
                !File.Exists(options.FamilyMappingFile))
            {
                options.FamilyMappingFile = string.Empty;
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
        }
    }

    private static void ClearViewFilter(IFCExportOptions options)
    {
        options.FilterViewId = ElementId.InvalidElementId;
        options.AddOption("VisibleElementsOfCurrentView", "true");
    }

    private static void DeletePartialExport(string path)
    {
        string? folder = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(folder))
            return;

        string name = IfcExportPath.ExportName(path);
        string extension = Path.GetExtension(path);
        if (string.IsNullOrWhiteSpace(extension))
            extension = ".ifc";

        foreach (string candidate in IfcExportPath.Candidates(folder, name, extension))
            TryDelete(candidate);

        TryDelete(Path.Combine(folder, name + ".metro-cim-ifc.tmp"));
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    private static bool _resolverHooked;
    private static readonly List<string> ProbeDirectories = [];

    private static void EnsureAssemblyResolver(Document document)
    {
        foreach (string candidate in CandidateDllPaths(document))
        {
            string? directory = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                ProbeDirectories.Add(directory);
        }

        try
        {
            string? revitExe = Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(revitExe))
                ProbeDirectories.Add(Path.GetDirectoryName(revitExe)!);
        }
        catch (Exception)
        {
        }

        if (_resolverHooked)
            return;

        _resolverHooked = true;
        AppDomain.CurrentDomain.AssemblyResolve += (_, args) => LoadFromProbe(new AssemblyName(args.Name).Name);
        AssemblyLoadContext? context = AssemblyLoadContext.GetLoadContext(typeof(IfcExporter).Assembly);
        if (context is not null)
            context.Resolving += (_, name) => LoadFromProbe(name.Name);
    }

    private static Assembly? LoadFromProbe(string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName))
            return null;

        foreach (string directory in ProbeDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.Combine(directory, assemblyName + ".dll");
            if (!File.Exists(path))
                continue;

            try
            {
                return Assembly.LoadFrom(path);
            }
            catch (Exception)
            {
            }
        }

        return null;
    }

    private static Assembly? FindIfcUiAssembly(Document document)
    {
        EnsureAssemblyResolver(document);
        foreach (Assembly assembly in EnumerateAssemblies())
        {
            string? name = assembly.GetName().Name;
            if (name is null)
                continue;

            if (name.Equals("Autodesk.IFC.Export.UI", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("IFCExporterUIOverride", StringComparison.OrdinalIgnoreCase))
            {
                return assembly;
            }

            if (name.Contains("IFC", StringComparison.OrdinalIgnoreCase) &&
                FindType(assembly, "IFCExportConfigurationsMap") is not null)
            {
                return assembly;
            }
        }

        foreach (string path in CandidateDllPaths(document))
        {
            if (!File.Exists(path))
                continue;

            try
            {
                AssemblyLoadContext? context = AssemblyLoadContext.GetLoadContext(typeof(IfcExporter).Assembly);
                return context is not null
                    ? context.LoadFromAssemblyPath(path)
                    : Assembly.LoadFrom(path);
            }
            catch (Exception)
            {
                // Try the next candidate path.
            }
        }

        return null;
    }

    private static IEnumerable<string> CandidateDllPaths(Document document)
    {
        var directories = new List<string>();
        try
        {
            string? revitExe = Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(revitExe))
                directories.Add(Path.GetDirectoryName(revitExe)!);
        }
        catch (Exception)
        {
            // Main module path can be restricted.
        }

        directories.Add(@"C:\Program Files\Autodesk\Revit 2025");

        string version = document.Application.VersionNumber;
        directories.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Autodesk",
            $"Revit {version}"));

        string? apiDir = Path.GetDirectoryName(typeof(Document).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(apiDir))
            directories.Add(apiDir);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory) || !seen.Add(directory))
                continue;

            yield return Path.Combine(directory, "AddIns", "IFCExporterUI", "Autodesk.IFC.Export.UI.dll");
            yield return Path.Combine(directory, "Autodesk.IFC.Export.UI.dll");
            yield return Path.Combine(directory, "Revit.IFC.Export.dll");
        }
    }

    private static IEnumerable<Assembly> EnumerateAssemblies()
    {
        foreach (AssemblyLoadContext context in AssemblyLoadContext.All)
        {
            foreach (Assembly assembly in context.Assemblies)
                yield return assembly;
        }
    }

    private static Type? FindType(Assembly assembly, string simpleName)
    {
        Type? exact = assembly.GetType($"Revit.IFC.Export.Utility.{simpleName}")
                      ?? assembly.GetType($"BIM.IFC.Export.UI.{simpleName}")
                      ?? assembly.GetType($"Autodesk.IFC.Export.UI.{simpleName}");
        if (exact is not null)
            return exact;

        try
        {
            return assembly.GetTypes().FirstOrDefault(type => type.Name == simpleName);
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.FirstOrDefault(type => type?.Name == simpleName);
        }
    }

    private static object? CreateMap(Type mapType, Document document)
    {
        ConstructorInfo? withDocument = mapType.GetConstructor([typeof(Document)]);
        if (withDocument is not null)
            return withDocument.Invoke([document]);

        object? map = Activator.CreateInstance(mapType);
        PropertyInfo? documentProperty = mapType.GetProperty("Document");
        MethodInfo? setter = documentProperty?.GetSetMethod(nonPublic: true);
        setter?.Invoke(map, [document]);
        return map;
    }

    private static bool ApplyOptions(object config, Document document, IFCExportOptions options, ElementId filterViewId)
    {
        foreach (MethodInfo method in config.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.Name != "UpdateOptions")
                continue;

            ParameterInfo[] parameters = method.GetParameters();
            try
            {
                if (parameters.Length == 4 &&
                    parameters[0].ParameterType == typeof(Document) &&
                    parameters[1].ParameterType == typeof(IFCExportOptions))
                {
                    foreach (bool mappingFlag in new[] { false, true })
                    {
                        try
                        {
                            method.Invoke(config, [document, options, filterViewId, mappingFlag]);
                            return true;
                        }
                        catch (TargetInvocationException)
                        {
                        }
                    }
                }

                if (parameters.Length == 3 &&
                    parameters[0].ParameterType == typeof(Document) &&
                    parameters[1].ParameterType == typeof(IFCExportOptions))
                {
                    method.Invoke(config, [document, options, filterViewId]);
                    return true;
                }

                if (parameters.Length == 2 &&
                    parameters[0].ParameterType == typeof(IFCExportOptions))
                {
                    method.Invoke(config, [options, filterViewId]);
                    return true;
                }
            }
            catch (TargetInvocationException)
            {
                // Try the next UpdateOptions overload.
            }
        }

        return false;
    }

    private static void SetActiveViewId(object config, ElementId viewId)
    {
        PropertyInfo? property = config.GetType().GetProperty("ActiveViewId");
        if (property is null || !property.CanWrite)
            return;

        if (property.PropertyType == typeof(ElementId))
            property.SetValue(config, viewId);
        else if (property.PropertyType == typeof(long))
            property.SetValue(config, viewId.Value);
        else if (property.PropertyType == typeof(int))
            property.SetValue(config, (int)viewId.Value);
    }

    private static bool GetBool(object target, string propertyName)
    {
        object? value = target.GetType().GetProperty(propertyName)?.GetValue(target);
        return value is true;
    }

    private static object? GetStaticProperty(Type? type, string propertyName)
    {
        try
        {
            return type?.GetProperty(
                propertyName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryFindSetupTypes(
        Document document,
        Assembly uiAssembly,
        out Type mapType,
        out Type configType,
        out Assembly setupAssembly)
    {
        mapType = null!;
        configType = null!;
        setupAssembly = uiAssembly;
        Type? fallbackMap = null;
        Type? fallbackConfig = null;
        Assembly? fallbackAssembly = null;

        foreach (Assembly assembly in EnumerateConfigurationAssemblies(document, uiAssembly))
        {
            Type? map = FindType(assembly, "IFCExportConfigurationsMap");
            Type? config = FindType(assembly, "IFCExportConfiguration");
            if (map is null || config is null)
                continue;

            if (map.Namespace is "Revit.IFC.Export.Utility")
            {
                mapType = map;
                configType = config;
                setupAssembly = assembly;
                return true;
            }

            fallbackMap ??= map;
            fallbackConfig ??= config;
            fallbackAssembly ??= assembly;
        }

        if (fallbackMap is null || fallbackConfig is null || fallbackAssembly is null)
            return false;

        mapType = fallbackMap;
        configType = fallbackConfig;
        setupAssembly = fallbackAssembly;
        return true;
    }

    private static IEnumerable<Assembly> EnumerateConfigurationAssemblies(Document document, Assembly uiAssembly)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { uiAssembly.FullName ?? uiAssembly.GetName().Name ?? "ui" };
        yield return uiAssembly;

        foreach (Assembly assembly in EnumerateAssemblies())
        {
            string? name = assembly.GetName().Name;
            if (name is null || !seen.Add(assembly.FullName ?? name))
                continue;

            if (name.Equals("Revit.IFC.Export", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Autodesk.IFC.Export.UI", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("IFCExporterUIOverride", StringComparison.OrdinalIgnoreCase))
            {
                yield return assembly;
            }
        }

        foreach (string path in CandidateDllPaths(document))
        {
            if (!File.Exists(path))
                continue;

            string key = path;
            if (!seen.Add(key))
                continue;

            Assembly? loaded = LoadFromPath(path);
            if (loaded is not null)
                yield return loaded;
        }
    }

    private static Assembly? LoadFromPath(string path)
    {
        try
        {
            AssemblyLoadContext? context = AssemblyLoadContext.GetLoadContext(typeof(IfcExporter).Assembly);
            return context is not null
                ? context.LoadFromAssemblyPath(path)
                : Assembly.LoadFrom(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static List<(string Name, object Config)> CollectSetups(object map)
    {
        var setups = new List<(string Name, object Config)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Type mapType = map.GetType();
        AddSetups(mapType.GetProperty("Values")?.GetValue(map), setups, seen);
        AddSetups(mapType.GetProperty("Configurations")?.GetValue(map), setups, seen);
        AddSetups(map, setups, seen);
        return setups;
    }

    private static void AddSetups(
        object? source,
        List<(string Name, object Config)> setups,
        HashSet<string> seen)
    {
        if (source is not IEnumerable enumerable || source is string)
            return;

        foreach (object item in enumerable)
        {
            object config = item;
            PropertyInfo? valueProperty = item.GetType().GetProperty("Value");
            if (valueProperty is not null)
                config = valueProperty.GetValue(item) ?? item;

            if (config.GetType().GetProperty("Name")?.GetValue(config) is string name &&
                !string.IsNullOrWhiteSpace(name) &&
                seen.Add(name))
            {
                setups.Add((name, config));
            }
        }
    }

    private static void AddSavedConfigurations(
        Type mapType,
        object map,
        Document document,
        object? lastSelected)
    {
        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        foreach (MethodInfo method in mapType.GetMethods(flags))
        {
            if (method.Name != "AddSavedConfigurations")
                continue;

            ParameterInfo[] parameters = method.GetParameters();
            object?[]? args = null;
            if (parameters.Length == 0)
            {
                args = [];
            }
            else if (parameters.Length == 1 && parameters[0].ParameterType == typeof(Document))
            {
                args = [document];
            }
            else if (parameters.Length == 1 && TryCreateSavedConfigArgument(parameters[0].ParameterType, lastSelected, out object argument))
            {
                args = [argument];
            }
            else if (parameters.Length == 1 && lastSelected is not null &&
                     parameters[0].ParameterType.IsInstanceOfType(lastSelected))
            {
                args = [lastSelected];
            }

            if (args is null)
                continue;

            try
            {
                method.Invoke(map, args);
                return;
            }
            catch (TargetInvocationException)
            {
            }
            catch (ArgumentException)
            {
            }
        }
    }

    private static bool TryCreateSavedConfigArgument(
        Type parameterType,
        object? lastSelected,
        out object argument)
    {
        argument = null!;
        Type? valueType = GetDictionaryValueType(parameterType);
        if (valueType is null)
            return false;

        Type concrete = typeof(Dictionary<,>).MakeGenericType(typeof(string), valueType);
        object dict = Activator.CreateInstance(concrete)!;
        MethodInfo add = concrete.GetMethod("Add")!;

        if (lastSelected is IDictionary existing)
        {
            foreach (DictionaryEntry entry in existing)
            {
                if (entry.Key is string name &&
                    !string.IsNullOrWhiteSpace(name) &&
                    entry.Value is not null &&
                    valueType.IsInstanceOfType(entry.Value))
                {
                    add.Invoke(dict, [name, entry.Value]);
                }
            }
        }
        else if (lastSelected is not null && valueType.IsInstanceOfType(lastSelected))
        {
            string? name = lastSelected.GetType().GetProperty("Name")?.GetValue(lastSelected) as string;
            if (!string.IsNullOrWhiteSpace(name))
                add.Invoke(dict, [name, lastSelected]);
        }

        argument = dict;
        return parameterType.IsInstanceOfType(dict);
    }

    private static Type? GetDictionaryValueType(Type parameterType)
    {
        Type? dictionary = parameterType.IsGenericType ? parameterType : null;
        if (dictionary is null)
        {
            dictionary = parameterType.GetInterfaces()
                .FirstOrDefault(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IDictionary<,>));
        }

        if (dictionary is null || !dictionary.IsGenericType)
            return null;

        Type definition = dictionary.GetGenericTypeDefinition();
        if (definition != typeof(IDictionary<,>) && definition != typeof(Dictionary<,>))
            return null;

        Type[] args = dictionary.GetGenericArguments();
        return args.Length == 2 && args[0] == typeof(string) ? args[1] : null;
    }

    private static void SetStaticProperty(Type? type, string propertyName, object? value)
    {
        if (type is null)
            return;

        PropertyInfo? property = type.GetProperty(
            propertyName,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo? setter = property?.GetSetMethod(nonPublic: true);
        if (setter is null)
            return;

        try
        {
            setter.Invoke(null, [value]);
        }
        catch (Exception)
        {
        }
    }

    private static object? Invoke(Type type, string name, object? instance, object?[] args)
    {
        TryInvoke(type, name, instance, args, out object? result);
        return result;
    }

    private static bool TryInvoke(Type type, string name, object? instance, object?[] args) =>
        TryInvoke(type, name, instance, args, out _);

    private static bool TryInvoke(Type type, string name, object? instance, object?[] args, out object? result)
    {
        result = null;
        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        foreach (MethodInfo method in type.GetMethods(flags))
        {
            if (method.Name != name)
                continue;

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != args.Length)
                continue;

            try
            {
                result = method.Invoke(instance, args);
                return true;
            }
            catch (TargetInvocationException)
            {
                continue;
            }
            catch (ArgumentException)
            {
                // Wrong overload.
            }
        }

        return false;
    }
}

public readonly record struct IfcExportOutcome(
    bool Success,
    string SetupName,
    string? Path,
    string? Error,
    string? Notice = null)
{
    public static IfcExportOutcome Succeeded(string setupName, string path, string? notice = null) =>
        new(true, setupName, path, null, notice);

    public static IfcExportOutcome Failed(string setupName, string error) =>
        new(false, setupName, null, error);
}
