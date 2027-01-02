# Terrain detail PBR textures

The eight `*-albedo.png` and `*-normal.png` files in this directory are AI-generated textures
(Doubao `image_gen`, 1536² prompt-to-image), post-processed into tileable 1024² PBR maps by
`_scratch/make_doubao_details.py`. Raw generations are kept under
`artifacts/textures/doubao_gen/` (not committed); no watermark was present on the four raw images.

| Local material | Prompt theme | Raw file |
| --- | --- | --- |
| grass | seamless top-down grass ground | `artifacts/textures/doubao_gen/grass-albedo-raw.png` |
| rock | seamless top-down cracked rock ground | `artifacts/textures/doubao_gen/rock-albedo-raw.png` |
| sand | seamless top-down desert sand with wind ripples | `artifacts/textures/doubao_gen/sand-albedo-raw.png` |
| snow | seamless top-down snow field | `artifacts/textures/doubao_gen/snow-albedo-raw.png` |

Processing applied by the script:

- `*-albedo.png`: linearise the sRGB raw image, flatten low-frequency illumination per channel
  (wrap-aware gaussian, sigma = 9 % of the tile), roll half a tile and cosine-crossfade a band of
  width N/9 across the centre cross so the map is periodic, LANCZOS downscale to 1024², RGBA8, sRGB.
- `*-normal.png`: height = luminance high-pass (sigma 3 px) of the albedo, periodic central
  differences -> OpenGL-convention tangent normal (RGB, +Y up); the slope scale is solved so the XY
  RMS matches the previous maps (grass .15 rock .25 sand .14 snow .22). Alpha carries roughness:
  material prior (grass .93 rock .62 sand .93 snow .80) modulated by the sigma-10 px luminance
  high-pass so bright/specular areas are smoother and dark crevices rougher.
- The shader constant `DetailAlbedoMean[4]` in `src/TSP.Render/ShaderSources.cs` must equal the
  measured linear albedo mean printed by the script (it normalises detail contrast to ~1.0).

The previous CC0 set (Poly Haven: Grass Ground by Charlotte Baglioni; Rocks Ground 04, Coast Sand 02,
Snow 02 by Rob Tuytel, <https://polyhaven.com/license>) is archived at
`artifacts/textures/doubao_gen/polyhaven_backup/` and still in git history; its measured linear
albedo means are recorded in the `DetailAlbedoMean` comment in `ShaderSources.cs`.
