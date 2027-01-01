SMAA 1x lookup tables in this folder
====================================

- Source: https://github.com/iryoku/smaa (commit 71c806a838bdd7d517df19192a20f0c61b3ca29d)
- AreaTex.h -> SmaaAreaTex.bin (160x560, RG8, 179200 bytes)
- SearchTex.h -> SmaaSearchTex.bin (64x16, R8, 1024 bytes)
- Licence: MIT, see SMAA-LICENSE.txt (copy of upstream LICENSE.txt)
- Regenerate / verify: python tools/SmaaTools/fetch_luts.py

The shaders in src/TSP.Render/ShaderSources.Smaa.cs are a GLSL 450 port of the SMAA 1x
pipeline from the same upstream reference implementation (SMAA.hlsl, MIT).