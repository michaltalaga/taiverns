using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.Unirig;

/// <summary>
/// The folder UniRig runs in while a model is loaded, made at load and deleted at unload. It holds a copy of UniRig's configs,
/// which name its checkpoints by paths of UniRig's own and its skeleton model's settings by a model on Hugging Face, with
/// those lines changed to name the model's files on this machine and the settings the plugin carries (<see cref="Changes"/>);
/// and those settings: OPT-350m's config, which UniRig's skeleton model is built from, its weights coming from the checkpoint.
/// </summary>
internal sealed class RigRunFolder : IDisposable
{
    public const string Configs = "configs", OptConfig = "opt-350m";

    private RigRunFolder(DirectoryInfo folder) => Folder = folder;

    public DirectoryInfo Folder { get; }

    /// <summary>The folder for a model's two checkpoints, in <paramref name="into"/>, made afresh from UniRig's source in <paramref name="source"/>.</summary>
    public static RigRunFolder Make(DirectoryInfo source, DirectoryInfo into, FileInfo skeleton, FileInfo skin)
    {
        var configs = new DirectoryInfo(Path.Combine(source.FullName, Configs));
        if (!configs.Exists) throw new EngineException($"{source.FullName} has no {Configs} folder: it isn't UniRig's source.");
        if (into.Exists) into.Delete(recursive: true);
        Copy(configs, into.CreateSubdirectory(Configs));
        var opt = into.CreateSubdirectory(OptConfig);
        using (var settings = typeof(RigRunFolder).Assembly.GetManifestResourceStream("Taiverns.Worker.Plugins.Unirig.opt-350m.config.json")!)
        using (var file = File.Create(Path.Combine(opt.FullName, "config.json")))
            settings.CopyTo(file);
        foreach (var change in Changes(opt.FullName, skeleton.FullName, skin.FullName)) change.Make(new FileInfo(Path.Combine(into.FullName, Configs, change.File)));
        return new RigRunFolder(into);
    }

    /// <summary>
    /// The lines of UniRig's configs the plugin changes: where its skeleton model's settings are, and its two checkpoints, which
    /// UniRig would otherwise fetch from Hugging Face; and how the skin's voxels are made, with Open3D rather than pyrender, which
    /// needs an OpenGL that no wheel brings (UniRig's config says to switch where pyrender doesn't work).
    /// </summary>
    internal static IReadOnlyList<ConfigChange> Changes(string optConfig, string skeleton, string skin) =>
    [
        new("model/unirig_ar_350m_1024_81920_float32.yaml", "pretrained_model_name_or_path: facebook/opt-350m", $"pretrained_model_name_or_path: {Yaml(optConfig)}"),
        new("task/quick_inference_skeleton_articulationxl_ar_256.yaml", "resume_from_checkpoint: experiments/skeleton/articulation-xl_quantization_256/model.ckpt", $"resume_from_checkpoint: {Yaml(skeleton)}"),
        new("task/quick_inference_unirig_skin.yaml", "resume_from_checkpoint: experiments/skin/articulation-xl/model.ckpt", $"resume_from_checkpoint: {Yaml(skin)}"),
        new("transform/inference_skin_transform.yaml", "backend: pyrender # switch to 'open3d' if pyrender does not work", "backend: open3d"),
    ];

    /// <summary>A path as a YAML string: quoted, with / between its folders, which Windows takes too.</summary>
    internal static string Yaml(string path) => $"'{path.Replace('\\', '/').Replace("'", "''", StringComparison.Ordinal)}'";

    public void Dispose()
    {
        Folder.Refresh();
        if (Folder.Exists) Folder.Delete(recursive: true);
    }

    private static void Copy(DirectoryInfo from, DirectoryInfo to)
    {
        foreach (var file in from.EnumerateFiles()) file.CopyTo(Path.Combine(to.FullName, file.Name));
        foreach (var folder in from.EnumerateDirectories()) Copy(folder, to.CreateSubdirectory(folder.Name));
    }
}

/// <summary>A line of one of UniRig's configs, by its path in the configs, as UniRig has it and as the plugin needs it.</summary>
internal sealed record ConfigChange(string File, string Line, string Changed)
{
    /// <summary>Changes the line in <paramref name="config"/>, keeping its indentation; a config without it is of another commit of UniRig's.</summary>
    public void Make(FileInfo config)
    {
        var lines = System.IO.File.ReadAllLines(config.FullName);
        var at = Array.FindIndex(lines, line => line.Trim() == Line);
        if (at < 0) throw new EngineException($"UniRig's {File} has no line \"{Line}\": the plugin's changes are for another commit of UniRig's.");
        lines[at] = lines[at][..(lines[at].Length - lines[at].TrimStart().Length)] + Changed;
        System.IO.File.WriteAllLines(config.FullName, lines);
    }
}
