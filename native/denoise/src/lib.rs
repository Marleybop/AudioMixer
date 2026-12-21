//! A small C interface to DeepFilterNet for AudioMixer.
//!
//! DeepFilterNet's own C API panics on bad input, and a panic that crosses into C# aborts the whole process. Every
//! function here catches panics and reports failure through its return value instead, so AudioMixer can turn noise
//! cancelling off and carry on.

use std::ffi::{c_char, CStr};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::PathBuf;

use df::tract::{DfParams, DfTract, RuntimeParams};
use ndarray::{ArrayView2, ArrayViewMut2};

pub struct Denoiser(DfTract);

/// Loads the model (a DeepFilterNet tar.gz) for one channel. Returns null on any failure.
///
/// # Safety
/// `model_path` must be a valid, NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn am_denoise_create(model_path: *const c_char, atten_lim_db: f32) -> *mut Denoiser {
    if model_path.is_null() {
        return std::ptr::null_mut();
    }
    let result = catch_unwind(|| {
        let path = CStr::from_ptr(model_path).to_str().ok()?;
        let params = DfParams::new(PathBuf::from(path)).ok()?;
        let runtime = RuntimeParams::default_with_ch(1).with_atten_lim(atten_lim_db);
        let model = DfTract::new(params, &runtime).ok()?;
        Some(Box::into_raw(Box::new(Denoiser(model))))
    });
    match result {
        Ok(Some(ptr)) => ptr,
        _ => std::ptr::null_mut(),
    }
}

/// Samples per frame (10 ms at 48 kHz for DeepFilterNet 3), or 0 for a null handle.
///
/// # Safety
/// `denoiser` must come from `am_denoise_create` and not be freed.
#[no_mangle]
pub unsafe extern "C" fn am_denoise_frame_length(denoiser: *const Denoiser) -> usize {
    denoiser.as_ref().map_or(0, |d| d.0.hop_size)
}

/// The model's sample rate, or 0 for a null handle.
///
/// # Safety
/// As for `am_denoise_frame_length`.
#[no_mangle]
pub unsafe extern "C" fn am_denoise_sample_rate(denoiser: *const Denoiser) -> usize {
    denoiser.as_ref().map_or(0, |d| d.0.sr)
}

/// Frames of look-ahead the model needs (its delay is this many frames plus one).
///
/// # Safety
/// As for `am_denoise_frame_length`.
#[no_mangle]
pub unsafe extern "C" fn am_denoise_lookahead(denoiser: *const Denoiser) -> usize {
    denoiser.as_ref().map_or(0, |d| d.0.lookahead)
}

/// How far noise may be turned down, in dB (100 = remove it completely).
///
/// # Safety
/// As for `am_denoise_frame_length`.
#[no_mangle]
pub unsafe extern "C" fn am_denoise_set_atten_lim(denoiser: *mut Denoiser, atten_lim_db: f32) -> i32 {
    let Some(d) = denoiser.as_mut() else { return -1 };
    match catch_unwind(AssertUnwindSafe(|| d.0.set_atten_lim(atten_lim_db))) {
        Ok(()) => 0,
        Err(_) => -2,
    }
}

/// Cleans one frame: `input` and `output` each hold exactly `length` samples, which must equal the frame length.
/// Returns 0 on success; on failure the output is left untouched and a negative code is returned.
///
/// # Safety
/// `input` and `output` must point to `length` valid floats; they may not overlap.
#[no_mangle]
pub unsafe extern "C" fn am_denoise_process(
    denoiser: *mut Denoiser,
    input: *const f32,
    output: *mut f32,
    length: usize,
) -> i32 {
    let Some(d) = denoiser.as_mut() else { return -1 };
    if input.is_null() || output.is_null() || length != d.0.hop_size {
        return -1;
    }
    let result = catch_unwind(AssertUnwindSafe(|| {
        let noisy = ArrayView2::from_shape_ptr((1, length), input);
        let enhanced = ArrayViewMut2::from_shape_ptr((1, length), output);
        d.0.process(noisy, enhanced)
    }));
    match result {
        Ok(Ok(_)) => 0,
        Ok(Err(_)) => -3,
        Err(_) => -2,
    }
}

/// Frees a handle from `am_denoise_create`. Null is ignored.
///
/// # Safety
/// `denoiser` must come from `am_denoise_create` and not be used afterwards.
#[no_mangle]
pub unsafe extern "C" fn am_denoise_free(denoiser: *mut Denoiser) {
    if !denoiser.is_null() {
        drop(Box::from_raw(denoiser));
    }
}
