use std::collections::HashMap;
use std::io::Cursor;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::UNIX_EPOCH;

use anyhow::{bail, Context, Result};
use image::codecs::jpeg::JpegEncoder;
use image::{ColorType, ImageEncoder, Rgb, RgbImage};

const MAX_CACHE_ENTRIES: usize = 128;

#[derive(Clone, Debug, Hash, PartialEq, Eq)]
struct CacheKey {
    path: PathBuf,
    modified_unix_ms: u64,
    max_px: u32,
}

/// Thread-safe bounded thumbnail cache keyed by `(canonical_path, modified_ms, max_px)`.
pub struct ThumbnailCache {
    entries: Mutex<HashMap<CacheKey, (u64, u32, u32, Vec<u8>)>>,
    clock: Mutex<u64>,
}

impl Default for ThumbnailCache {
    fn default() -> Self {
        Self::new()
    }
}

impl ThumbnailCache {
    pub fn new() -> Self {
        Self {
            entries: Mutex::new(HashMap::new()),
            clock: Mutex::new(0),
        }
    }

    pub fn get_or_generate(&self, full_path: &Path, max_px: u32) -> Result<(u32, u32, Vec<u8>)> {
        let clamped = max_px.clamp(64, 512);
        let meta = std::fs::metadata(full_path)
            .with_context(|| format!("stat file for thumbnail: {:?}", full_path))?;
        if !meta.is_file() {
            bail!("thumbnail target is not a file");
        }
        let modified_unix_ms = meta
            .modified()
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_millis() as u64)
            .unwrap_or(0);

        let key = CacheKey {
            path: full_path.to_path_buf(),
            modified_unix_ms,
            max_px: clamped,
        };

        {
            let mut map = self.entries.lock().unwrap();
            if let Some((last_used, w, h, bytes)) = map.get_mut(&key) {
                let mut clk = self.clock.lock().unwrap();
                *clk += 1;
                *last_used = *clk;
                return Ok((*w, *h, bytes.clone()));
            }
        }

        let (w, h, jpeg) = generate_thumbnail_jpeg(full_path, clamped)?;

        {
            let mut map = self.entries.lock().unwrap();
            if map.len() >= MAX_CACHE_ENTRIES {
                if let Some(evict_key) = map
                    .iter()
                    .min_by_key(|(_, (used, _, _, _))| *used)
                    .map(|(k, _)| k.clone())
                {
                    map.remove(&evict_key);
                }
            }
            let mut clk = self.clock.lock().unwrap();
            *clk += 1;
            map.insert(key, (*clk, w, h, jpeg.clone()));
        }

        Ok((w, h, jpeg))
    }
}

/// Generate a compact JPEG thumbnail (quality 82) for images, videos, PDFs, Office docs, etc.
/// On Windows, prefers native Shell `IShellItemImageFactory` (`SIIGBF_THUMBNAILONLY`) so videos,
/// PDFs, and large 4K photos produce thumbnails fast without shipping external decoders.
pub fn generate_thumbnail_jpeg(full_path: &Path, max_px: u32) -> Result<(u32, u32, Vec<u8>)> {
    let clamped = max_px.clamp(64, 512);

    #[cfg(windows)]
    if let Some(res) = try_windows_shell_thumbnail(full_path, clamped) {
        return Ok(res);
    }

    let img = image::open(full_path)
        .with_context(|| format!("decode image thumbnail for {:?}", full_path))?;
    let thumb = img.thumbnail(clamped, clamped);
    let rgb = composite_rgba_to_rgb(&thumb.to_rgba8());
    let (w, h) = (rgb.width(), rgb.height());
    let jpeg = encode_jpeg(&rgb, 82)?;
    Ok((w, h, jpeg))
}

fn encode_jpeg(rgb: &RgbImage, quality: u8) -> Result<Vec<u8>> {
    let mut out = Cursor::new(Vec::new());
    let encoder = JpegEncoder::new_with_quality(&mut out, quality);
    encoder.write_image(rgb.as_raw(), rgb.width(), rgb.height(), ColorType::Rgb8.into())?;
    Ok(out.into_inner())
}

fn composite_rgba_to_rgb(rgba: &image::RgbaImage) -> RgbImage {
    // Composite transparent regions onto matte graphite (#16171A)
    const BG_R: u32 = 0x16;
    const BG_G: u32 = 0x17;
    const BG_B: u32 = 0x1A;

    let (w, h) = (rgba.width(), rgba.height());
    let mut rgb = RgbImage::new(w, h);
    for (x, y, p) in rgba.enumerate_pixels() {
        let a = p[3] as u32;
        if a == 255 {
            rgb.put_pixel(x, y, Rgb([p[0], p[1], p[2]]));
        } else if a == 0 {
            rgb.put_pixel(x, y, Rgb([BG_R as u8, BG_G as u8, BG_B as u8]));
        } else {
            let inv = 255 - a;
            let r = ((p[0] as u32 * a + BG_R * inv) / 255) as u8;
            let g = ((p[1] as u32 * a + BG_G * inv) / 255) as u8;
            let b = ((p[2] as u32 * a + BG_B * inv) / 255) as u8;
            rgb.put_pixel(x, y, Rgb([r, g, b]));
        }
    }
    rgb
}

#[cfg(windows)]
fn try_windows_shell_thumbnail(full_path: &Path, max_px: u32) -> Option<(u32, u32, Vec<u8>)> {
    use std::ffi::c_void;
    use std::os::windows::ffi::OsStrExt;
    use std::ptr;

    #[repr(C)]
    #[derive(Clone, Copy)]
    struct Guid {
        data1: u32,
        data2: u16,
        data3: u16,
        data4: [u8; 8],
    }

    #[repr(C)]
    #[derive(Clone, Copy)]
    struct Size {
        cx: i32,
        cy: i32,
    }

    #[repr(C)]
    struct Bitmap {
        bm_type: i32,
        bm_width: i32,
        bm_height: i32,
        bm_width_bytes: i32,
        bm_planes: u16,
        bm_bits_pixel: u16,
        bm_bits: *mut c_void,
    }

    #[repr(C)]
    struct BitmapInfoHeader {
        bi_size: u32,
        bi_width: i32,
        bi_height: i32,
        bi_planes: u16,
        bi_bit_count: u16,
        bi_compression: u32,
        bi_size_image: u32,
        bi_x_pels_per_meter: i32,
        bi_y_pels_per_meter: i32,
        bi_clr_used: u32,
        bi_clr_important: u32,
    }

    #[link(name = "ole32")]
    extern "system" {
        fn CoInitializeEx(pv_reserved: *mut c_void, dw_co_init: u32) -> i32;
        fn CoUninitialize();
    }

    #[link(name = "shell32")]
    extern "system" {
        fn SHCreateItemFromParsingName(
            psz_path: *const u16,
            pbc: *mut c_void,
            riid: *const Guid,
            ppv: *mut *mut c_void,
        ) -> i32;
    }

    #[link(name = "gdi32")]
    extern "system" {
        fn GetObjectW(h: *mut c_void, c: i32, pv: *mut c_void) -> i32;
        fn DeleteObject(ho: *mut c_void) -> i32;
        fn CreateCompatibleDC(hdc: *mut c_void) -> *mut c_void;
        fn DeleteDC(hdc: *mut c_void) -> i32;
        fn GetDIBits(
            hdc: *mut c_void,
            hbm: *mut c_void,
            start: u32,
            c_lines: u32,
            lpv_bits: *mut c_void,
            lpbmi: *mut BitmapInfoHeader,
            usage: u32,
        ) -> i32;
    }

    const COINIT_APARTMENTTHREADED: u32 = 0x2;
    const SIIGBF_BIGGERSIZEOK: u32 = 0x0000_0001;
    const SIIGBF_THUMBNAILONLY: u32 = 0x0000_0008;
    const BI_RGB: u32 = 0;
    const DIB_RGB_COLORS: u32 = 0;
    const S_OK: i32 = 0;
    const S_FALSE: i32 = 1;

    // {BCC18B79-BA16-442F-80C4-8A59C30C463B}
    const IID_ISHELL_ITEM_IMAGE_FACTORY: Guid = Guid {
        data1: 0xBCC1_8B79,
        data2: 0xBA16,
        data3: 0x442F,
        data4: [0x80, 0xC4, 0x8A, 0x59, 0xC3, 0x0C, 0x46, 0x3B],
    };

    let wide_path: Vec<u16> = full_path
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();

    unsafe {
        let co_hr = CoInitializeEx(ptr::null_mut(), COINIT_APARTMENTTHREADED);
        let should_uninit = co_hr == S_OK || co_hr == S_FALSE;

        let mut factory_ptr: *mut c_void = ptr::null_mut();
        let hr = SHCreateItemFromParsingName(
            wide_path.as_ptr(),
            ptr::null_mut(),
            &IID_ISHELL_ITEM_IMAGE_FACTORY,
            &mut factory_ptr,
        );

        let result = if hr == S_OK && !factory_ptr.is_null() {
            // COM vtable: [0] QueryInterface, [1] AddRef, [2] Release, [3] GetImage
            let vtable = *(factory_ptr as *const *const usize);
            let release: extern "system" fn(*mut c_void) -> u32 =
                std::mem::transmute(*vtable.add(2));
            let get_image: extern "system" fn(*mut c_void, Size, u32, *mut *mut c_void) -> i32 =
                std::mem::transmute(*vtable.add(3));

            let mut hbitmap: *mut c_void = ptr::null_mut();
            let img_hr = get_image(
                factory_ptr,
                Size {
                    cx: max_px as i32,
                    cy: max_px as i32,
                },
                SIIGBF_THUMBNAILONLY | SIIGBF_BIGGERSIZEOK,
                &mut hbitmap,
            );

            let out = if img_hr == S_OK && !hbitmap.is_null() {
                let mut bmp = Bitmap {
                    bm_type: 0,
                    bm_width: 0,
                    bm_height: 0,
                    bm_width_bytes: 0,
                    bm_planes: 0,
                    bm_bits_pixel: 0,
                    bm_bits: ptr::null_mut(),
                };
                let got_obj = GetObjectW(
                    hbitmap,
                    std::mem::size_of::<Bitmap>() as i32,
                    &mut bmp as *mut _ as *mut c_void,
                );
                let out_inner = if got_obj != 0 && bmp.bm_width > 0 && bmp.bm_height > 0 {
                    let w = bmp.bm_width as u32;
                    let h = bmp.bm_height as u32;
                    let mut bmi = BitmapInfoHeader {
                        bi_size: std::mem::size_of::<BitmapInfoHeader>() as u32,
                        bi_width: bmp.bm_width,
                        bi_height: -bmp.bm_height, // top-down DIB
                        bi_planes: 1,
                        bi_bit_count: 32,
                        bi_compression: BI_RGB,
                        bi_size_image: 0,
                        bi_x_pels_per_meter: 0,
                        bi_y_pels_per_meter: 0,
                        bi_clr_used: 0,
                        bi_clr_important: 0,
                    };
                    let hdc = CreateCompatibleDC(ptr::null_mut());
                    if !hdc.is_null() {
                        let mut bgra = vec![0u8; (w * h * 4) as usize];
                        let lines = GetDIBits(
                            hdc,
                            hbitmap,
                            0,
                            h,
                            bgra.as_mut_ptr() as *mut c_void,
                            &mut bmi,
                            DIB_RGB_COLORS,
                        );
                        DeleteDC(hdc);
                        if lines > 0 {
                            let any_alpha = bgra.chunks_exact(4).any(|p| p[3] != 0);
                            let mut rgb = RgbImage::new(w, h);
                            const BG_R: u32 = 0x16;
                            const BG_G: u32 = 0x17;
                            const BG_B: u32 = 0x1A;
                            for (idx, px) in bgra.chunks_exact(4).enumerate() {
                                let x = (idx as u32) % w;
                                let y = (idx as u32) / w;
                                let (b, g, r, a) = (px[0] as u32, px[1] as u32, px[2] as u32, px[3] as u32);
                                if !any_alpha || a == 255 {
                                    rgb.put_pixel(x, y, Rgb([r as u8, g as u8, b as u8]));
                                } else if a == 0 {
                                    rgb.put_pixel(x, y, Rgb([BG_R as u8, BG_G as u8, BG_B as u8]));
                                } else {
                                    let inv = 255 - a;
                                    rgb.put_pixel(
                                        x,
                                        y,
                                        Rgb([
                                            ((r * a + BG_R * inv) / 255) as u8,
                                            ((g * a + BG_G * inv) / 255) as u8,
                                            ((b * a + BG_B * inv) / 255) as u8,
                                        ]),
                                    );
                                }
                            }
                            encode_jpeg(&rgb, 82).ok().map(|jpeg| (w, h, jpeg))
                        } else {
                            None
                        }
                    } else {
                        None
                    }
                } else {
                    None
                };
                DeleteObject(hbitmap);
                out_inner
            } else {
                None
            };

            release(factory_ptr);
            out
        } else {
            None
        };

        if should_uninit {
            CoUninitialize();
        }
        result
    }
}
