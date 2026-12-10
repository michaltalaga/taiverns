using System.Runtime.InteropServices;
using System.Text;

namespace Taiverns.Worker.Plugins.StableDiffusionCpp;

/// <summary>
/// The stable-diffusion.cpp C API the plugin calls, as declared in include/stable-diffusion.h of the release it names
/// (<see cref="StableDiffusionCppPlugin.PinnedRelease"/>). The functions are bound by address once the engine is loaded from
/// its folder (<see cref="StableDiffusionCppEngine"/>), not imported by name: the library is wherever the worker put it.
/// Options are opaque key/value objects (the keys are listed in the release's docs/guides/c_api.md), so the only struct
/// shared with the engine is the progress event.
/// </summary>
internal static unsafe class Native
{
    public const int TensorU8 = 1;

    public enum Status { Ok, InvalidArgument, UnknownKey, TypeMismatch, OutOfRange, Unsupported, OutOfMemory, LoadFailed, GenerationFailed, Busy, Cancelled }

    public enum CancelMode { All, NewLatents, Reset }

    public enum MetadataFormat { Png, Jpeg, Xmp, Avi }

    /// <summary>sd_generation_progress_t: the strings are valid only during the callback; a total of 0 means unknown.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GenerationProgress
    {
        public byte* Stage, Detail, Unit;
        public int SamplePass;
        public long Completed, Total;
    }

    /// <summary>sd_lora_t: a LoRA file and how strongly it applies. The setter copies the path. <c>IsHighNoise</c> is for the high-noise stage of video models.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LoraEntry
    {
        public byte IsHighNoise;
        public float Multiplier;
        public byte* Path;
    }

    // C's bool is one byte, passed and returned as such.
    public static delegate* unmanaged[Cdecl]<byte*> sd_get_last_error;
    public static delegate* unmanaged[Cdecl]<nint> sd_ctx_opt_create;
    public static delegate* unmanaged[Cdecl]<nint> sd_img_gen_opt_create;
    public static delegate* unmanaged[Cdecl]<nint, void> sd_opt_free;
    public static delegate* unmanaged[Cdecl]<nint, byte*, byte, Status> sd_opt_set_bool;
    public static delegate* unmanaged[Cdecl]<nint, byte*, long, Status> sd_opt_set_int;
    public static delegate* unmanaged[Cdecl]<nint, byte*, double, Status> sd_opt_set_float;
    public static delegate* unmanaged[Cdecl]<nint, byte*, byte*, Status> sd_opt_set_string;
    public static delegate* unmanaged[Cdecl]<nint, byte*, nint, Status> sd_opt_set_tensor;
    public static delegate* unmanaged[Cdecl]<nint, byte*, nint*, nuint, Status> sd_opt_set_tensors;
    public static delegate* unmanaged[Cdecl]<nint, byte*, LoraEntry*, nuint, Status> sd_opt_set_loras;
    public static delegate* unmanaged[Cdecl]<nint, nint*, Status> sd_ctx_create;
    public static delegate* unmanaged[Cdecl]<nint, void> sd_ctx_free;
    public static delegate* unmanaged[Cdecl]<nint, byte> sd_ctx_supports_image_generation;
    public static delegate* unmanaged[Cdecl]<nint, byte*> sd_get_model_version_name;
    public static delegate* unmanaged[Cdecl]<nint, nint, nint*, Status> sd_generate_image;
    public static delegate* unmanaged[Cdecl]<nint, CancelMode, void> sd_cancel_generation;
    public static delegate* unmanaged[Cdecl]<nint, nuint> sd_result_get_image_count;
    public static delegate* unmanaged[Cdecl]<nint, nuint, nint> sd_result_get_image;
    public static delegate* unmanaged[Cdecl]<nint, nuint, byte*> sd_result_get_generation_info;
    public static delegate* unmanaged[Cdecl]<nint, void> sd_result_free;
    public static delegate* unmanaged[Cdecl]<int, nuint, long*, void*, nuint, nint> sd_tensor_create;
    public static delegate* unmanaged[Cdecl]<nint, void> sd_tensor_free;
    public static delegate* unmanaged[Cdecl]<nint, nuint, long> sd_tensor_dim;
    public static delegate* unmanaged[Cdecl]<nint, nuint> sd_tensor_byte_size;
    public static delegate* unmanaged[Cdecl]<nint, void*> sd_tensor_data;
    public static delegate* unmanaged[Cdecl]<byte*, MetadataFormat, void**, nuint*, Status> sd_get_metadata_chunk;
    public static delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, int, float, void*, void>, void*, void> sd_set_progress_callback;
    public static delegate* unmanaged[Cdecl]<nint, delegate* unmanaged[Cdecl]<GenerationProgress*, void*, void>, void*, void> sd_set_generation_progress_callback;

    /// <summary>The functions above, by name: a build that lacks one isn't the release the plugin was written for.</summary>
    public static IReadOnlyList<string> Functions { get; } =
    [
        "sd_get_last_error", "sd_ctx_opt_create", "sd_img_gen_opt_create", "sd_opt_free", "sd_opt_set_bool", "sd_opt_set_int", "sd_opt_set_float", "sd_opt_set_string",
        "sd_opt_set_tensor", "sd_opt_set_tensors", "sd_opt_set_loras", "sd_ctx_create", "sd_ctx_free", "sd_ctx_supports_image_generation", "sd_get_model_version_name", "sd_generate_image",
        "sd_cancel_generation", "sd_result_get_image_count", "sd_result_get_image", "sd_result_get_generation_info", "sd_result_free", "sd_tensor_create", "sd_tensor_free",
        "sd_tensor_dim", "sd_tensor_byte_size", "sd_tensor_data", "sd_get_metadata_chunk", "sd_set_progress_callback", "sd_set_generation_progress_callback",
    ];

    /// <summary>Whether the functions are bound: the engine is loaded.</summary>
    public static bool Bound => sd_generate_image is not null;

    /// <summary>Binds every function of <see cref="Functions"/> to its address in the loaded library.</summary>
    public static void Bind(nint library)
    {
        void* Get(string name) => (void*)NativeLibrary.GetExport(library, name);
        sd_get_last_error = (delegate* unmanaged[Cdecl]<byte*>)Get(nameof(sd_get_last_error));
        sd_ctx_opt_create = (delegate* unmanaged[Cdecl]<nint>)Get(nameof(sd_ctx_opt_create));
        sd_img_gen_opt_create = (delegate* unmanaged[Cdecl]<nint>)Get(nameof(sd_img_gen_opt_create));
        sd_opt_free = (delegate* unmanaged[Cdecl]<nint, void>)Get(nameof(sd_opt_free));
        sd_opt_set_bool = (delegate* unmanaged[Cdecl]<nint, byte*, byte, Status>)Get(nameof(sd_opt_set_bool));
        sd_opt_set_int = (delegate* unmanaged[Cdecl]<nint, byte*, long, Status>)Get(nameof(sd_opt_set_int));
        sd_opt_set_float = (delegate* unmanaged[Cdecl]<nint, byte*, double, Status>)Get(nameof(sd_opt_set_float));
        sd_opt_set_string = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, Status>)Get(nameof(sd_opt_set_string));
        sd_opt_set_tensor = (delegate* unmanaged[Cdecl]<nint, byte*, nint, Status>)Get(nameof(sd_opt_set_tensor));
        sd_opt_set_tensors = (delegate* unmanaged[Cdecl]<nint, byte*, nint*, nuint, Status>)Get(nameof(sd_opt_set_tensors));
        sd_opt_set_loras = (delegate* unmanaged[Cdecl]<nint, byte*, LoraEntry*, nuint, Status>)Get(nameof(sd_opt_set_loras));
        sd_ctx_create = (delegate* unmanaged[Cdecl]<nint, nint*, Status>)Get(nameof(sd_ctx_create));
        sd_ctx_free = (delegate* unmanaged[Cdecl]<nint, void>)Get(nameof(sd_ctx_free));
        sd_ctx_supports_image_generation = (delegate* unmanaged[Cdecl]<nint, byte>)Get(nameof(sd_ctx_supports_image_generation));
        sd_get_model_version_name = (delegate* unmanaged[Cdecl]<nint, byte*>)Get(nameof(sd_get_model_version_name));
        sd_generate_image = (delegate* unmanaged[Cdecl]<nint, nint, nint*, Status>)Get(nameof(sd_generate_image));
        sd_cancel_generation = (delegate* unmanaged[Cdecl]<nint, CancelMode, void>)Get(nameof(sd_cancel_generation));
        sd_result_get_image_count = (delegate* unmanaged[Cdecl]<nint, nuint>)Get(nameof(sd_result_get_image_count));
        sd_result_get_image = (delegate* unmanaged[Cdecl]<nint, nuint, nint>)Get(nameof(sd_result_get_image));
        sd_result_get_generation_info = (delegate* unmanaged[Cdecl]<nint, nuint, byte*>)Get(nameof(sd_result_get_generation_info));
        sd_result_free = (delegate* unmanaged[Cdecl]<nint, void>)Get(nameof(sd_result_free));
        sd_tensor_create = (delegate* unmanaged[Cdecl]<int, nuint, long*, void*, nuint, nint>)Get(nameof(sd_tensor_create));
        sd_tensor_free = (delegate* unmanaged[Cdecl]<nint, void>)Get(nameof(sd_tensor_free));
        sd_tensor_dim = (delegate* unmanaged[Cdecl]<nint, nuint, long>)Get(nameof(sd_tensor_dim));
        sd_tensor_byte_size = (delegate* unmanaged[Cdecl]<nint, nuint>)Get(nameof(sd_tensor_byte_size));
        sd_tensor_data = (delegate* unmanaged[Cdecl]<nint, void*>)Get(nameof(sd_tensor_data));
        sd_get_metadata_chunk = (delegate* unmanaged[Cdecl]<byte*, MetadataFormat, void**, nuint*, Status>)Get(nameof(sd_get_metadata_chunk));
        sd_set_progress_callback = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, int, float, void*, void>, void*, void>)Get(nameof(sd_set_progress_callback));
        sd_set_generation_progress_callback = (delegate* unmanaged[Cdecl]<nint, delegate* unmanaged[Cdecl]<GenerationProgress*, void*, void>, void*, void>)Get(nameof(sd_set_generation_progress_callback));
    }

    /// <summary>The engine's diagnostic for the call that just failed, on this thread: read it before any other engine call.</summary>
    public static string LastError() => Text(sd_get_last_error()) ?? "";

    public static string? Text(byte* text) => text is null ? null : Marshal.PtrToStringUTF8((nint)text);

    /// <summary>A string as the engine takes it: UTF-8, ending in a zero byte.</summary>
    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");
}
