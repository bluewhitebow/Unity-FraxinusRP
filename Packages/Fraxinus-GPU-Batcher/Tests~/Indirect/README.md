# Indirect backend graphics checks

These Editor entry points use the Duckov project's Fraxinus renderer and Terrain Demo Rock material.
In a disposable copy of the project, place the test scripts in `Assets/Editor`. Run the checks
with a graphics device and the project's Tuanjie editor. The first renders a fresh scene
twice and reads the indexed arguments for the active command. The second enters Play Mode and
exits after checking GameObject and Terrain ownership. Both write results under `SmokeResults`.

```powershell
& $editor -batchmode -force-d3d11 -projectPath $project -executeMethod DuckovIndirectSmoke.Run -quit -logFile "$project/graphics-check.log"
& $editor -batchmode -force-d3d11 -projectPath $project -executeMethod DuckovIndirectPlaySmoke.Run -logFile "$project/ownership-check.log"
& $editor -batchmode -force-d3d11 -projectPath $project -executeMethod DuckovTerrainIndirectSwitch.Run -logFile "$project/terrain-switch.log"
& $editor -batchmode -force-d3d11 -projectPath $project -executeMethod DuckovIndirectHZBProof.Run -logFile "$project/indirect-hzb.log"
& $editor -batchmode -force-d3d11 -projectPath $project -executeMethod DuckovIndirectHZBProof.RunTexture -logFile "$project/texture-hzb.log"
& $editor -batchmode -force-d3d11 -projectPath $project -executeMethod DuckovMatrixAtlasProof.Run -quit -logFile "$project/matrix-atlas.log"
& $editor -batchmode -force-d3d11 -projectPath $project -executeMethod DuckovUniformPageProof.Run -quit -logFile "$project/uniform-pages.log"
```

On Tuanjie 1.11.2 with Direct3D 11, each backend produced one active draw and four visible
instances from six inputs. Both covered the same 5,315 pixels and produced identical colors
in the fixed Rock test using the camera's GBuffer. The graphics check measures silhouette
and visibility. The Play Mode check covers disabling a group, re-enabling it, adding a second camera,
and preserving the scene renderers of mixed groups, unselected groups and Terrain foliage.

The terrain switch check opens the project's Terrain Demo, waits for all nine tiles, and switches
from BRG to Indirect and back. It pauses Play mode for the final switch to Indirect.
It checks ownership of 90,000 trees, reads the actual indexed draw arguments for multiple tree
LODs and the Rock detail material, and exits with code 0 on success.

The HZB check puts 12 identifiable cubes behind the Terrain Demo's HZB Test Wall and four in
front. It reads the exact camera draw commands' GPU instance counts, atlas build version and
executed culling mode. History should draw 16 on the first frame and four on the next. A current
frame retest should draw four immediately. The check removes and restores the wall, disables HZB
and switches between two camera histories. Per-frame results are in `SmokeResults/IndirectHZB/results.txt`.

On Tuanjie 1.11.2 (D3D11), the recorded probe counts for the first frame, steady wall,
wall removal and the following frame were 16 / 4 / 4 / 16 in history mode and
4 / 4 / 16 / 16 with retest. Each HZB frame advanced that camera's atlas build version once.
Both cameras started with 16 and converged to four on their own history.
The Texture entry point checks the exact set of probe slots in the raster texture
after history culling and after a current-frame retest. On the buffer-copy fallback
it also compares each visible texture entry with the cull buffer.

The uniform-page check renders the same pattern through the vertex storage-buffer and
uniform-buffer paths on either side of the 240- and 992-instance page boundaries. It reads each indexed draw's
five argument words, verifies individual grid cells, and compares the colour outputs.
It also exercises two submesh materials sharing packed transforms, current-depth retest
and wall removal. See `SmokeResults/UniformPages/results.txt` and the captured PNGs.
