# Terrain detail PBR textures

The eight `*-albedo.png` and `*-normal.png` files in this directory are derived from
[Poly Haven](https://polyhaven.com/) CC0 texture assets. They are free to use, including
commercially, without attribution; this file records the provenance for maintenance.

| Local material | Poly Haven asset | Author | Source |
| --- | --- | --- | --- |
| grass | Grass Ground (`grass_ground`) | Charlotte Baglioni | <https://polyhaven.com/a/grass_ground> |
| rock | Rocks Ground 04 (`rocks_ground_04`) | Rob Tuytel | <https://polyhaven.com/a/rocks_ground_04> |
| sand | Coast Sand 02 (`coast_sand_02`) | Rob Tuytel | <https://polyhaven.com/a/coast_sand_02> |
| snow | Snow 02 (`snow_02`) | Rob Tuytel | <https://polyhaven.com/a/snow_02> |

Processing applied to the 1K source maps:

- `*-albedo.png`: the Poly Haven Diffuse map, sRGB, 1024×1024 RGBA.
- `*-normal.png`: the Poly Haven `nor_gl` normal map in RGB, with the roughness channel
  (`arm` green) packed into alpha, 1024×1024 RGBA.

Poly Haven license: <https://polyhaven.com/license> (CC0 1.0 Universal).
