namespace Taiverns.Worker.Plugins.Unirig;

/// <summary>One step of rigging a mesh: what it is for people, the arguments UniRig's Python is run with, and the file it makes.</summary>
internal sealed record RigStep(string Stage, IReadOnlyList<string> Arguments, FileInfo Output);

/// <summary>
/// The steps UniRig's own scripts take to rig a mesh (launch/inference in its repository), one Python run each, in the run
/// folder (<see cref="RigRunFolder"/>), whose configs they read by relative paths: the mesh is read into UniRig's arrays, a
/// skeleton is made of them, the skeleton is read the same way, the skin is weighted to its bones, and the rig is put on the
/// mesh as it came, its materials kept. Every path is absolute, so UniRig keeps each mesh's arrays beside it, in the todo's
/// work folder.
/// </summary>
internal static class RigSteps
{
    /// <summary>The files UniRig reads a mesh from, as its scripts name them.</summary>
    private const string Suffixes = "obj,fbx,FBX,dae,glb,gltf,vrm";

    /// <summary>What UniRig's scripts simplify a mesh to before making its skeleton: its own default.</summary>
    private const int FacesTarget = 50_000;

    /// <summary>The file UniRig keeps a mesh's arrays in, in a folder named after the mesh, beside it.</summary>
    private const string Arrays = "raw_data.npz";

    public const string SkeletonTask = "configs/task/quick_inference_skeleton_articulationxl_ar_256.yaml", SkinTask = "configs/task/quick_inference_unirig_skin.yaml";

    /// <summary>UniRig's modules the steps that don't make a model run: the one that reads a mesh, and the one that puts the rig on it.</summary>
    public const string ReadModule = "src.data.extract", MergeModule = "src.inference.merge";

    /// <summary>The tasks of the steps that make a model, which run.py runs: the skeleton's, and the skin's.</summary>
    public static IReadOnlyList<string> ModelTasks { get; } = [SkeletonTask, SkinTask];

    /// <summary>The modules of the steps that run no task.</summary>
    public static IReadOnlyList<string> Modules { get; } = [ReadModule, MergeModule];

    /// <summary>
    /// Runs UniRig's run.py with the arguments after it, once PyTorch is told it may load a <c>Box</c>, python-box's
    /// dictionary, from a checkpoint: the skin model's holds its settings in one, and PyTorch 2.6 and later load checkpoints
    /// with their weights alone unless told what else they may hold.
    /// </summary>
    public const string Boot = "import runpy, sys, box, torch; torch.serialization.add_safe_globals([box.Box]); sys.argv = sys.argv[1:]; runpy.run_path(sys.argv[0], run_name='__main__')";

    /// <summary>The steps that rig <paramref name="mesh"/>, in <paramref name="work"/>, with UniRig's source in <paramref name="source"/>.</summary>
    public static IReadOnlyList<RigStep> Of(DirectoryInfo source, FileInfo mesh, DirectoryInfo work, long seed)
    {
        FileInfo In(string name) => new(Path.Combine(work.FullName, name));
        var (skeleton, skin, rigged) = (In("skeleton.fbx"), In("skin.fbx"), In("rigged.glb"));
        var arrays = Path.Combine(work.FullName, "npz");
        var run = Path.Combine(source.FullName, "run.py");
        string[] Read(FileInfo input) => ["-m", ReadModule, "--config=configs/data/quick_inference.yaml", $"--require_suffix={Suffixes}", "--force_override=true", "--num_runs=1", "--id=0", "--time=taiverns", $"--faces_target_count={FacesTarget}", $"--input={input.FullName}", $"--output_dir={arrays}"];
        FileInfo ArraysOf(FileInfo input) => new(Path.Combine(input.DirectoryName!, Path.GetFileNameWithoutExtension(input.Name), Arrays));
        string[] Predict(string task, FileInfo input, FileInfo output) => ["-c", Boot, run, $"--task={task}", $"--seed={seed}", $"--input={input.FullName}", $"--output={output.FullName}", $"--npz_dir={arrays}"];
        return
        [
            new("reading the mesh", Read(mesh), ArraysOf(mesh)),
            new("making the skeleton", Predict(SkeletonTask, mesh, skeleton), skeleton),
            new("reading the skeleton", Read(skeleton), ArraysOf(skeleton)),
            new("weighting the skin", [.. Predict(SkinTask, skeleton, skin), $"--data_name={Arrays}"], skin),
            new("putting the rig on the mesh", ["-m", MergeModule, $"--require_suffix={Suffixes}", "--num_runs=1", "--id=0", $"--source={skin.FullName}", $"--target={mesh.FullName}", $"--output={rigged.FullName}"], rigged),
        ];
    }
}
