# Window table

The night lights need to know where each building model's lit windows are. The game's models are not readable while it
runs (the graphics card gives back zeros too), so the windows are found once, offline, from the game's own asset file,
and written to `src/WindowTable.cs`.

Run again after a game update that changes the buildings:

```sh
python3 -m venv /tmp/wt-venv && /tmp/wt-venv/bin/pip install UnityPy
/tmp/wt-venv/bin/python -I extract.py "<game>/Dice-Kingdoms_Data/sharedassets0.assets" /tmp/meshes.pkl
/tmp/wt-venv/bin/python -I table.py /tmp/meshes.pkl ../../src/WindowTable.cs
```

`extract.py` dumps the building meshes (positions, palette coordinates, triangles) and the emission palette.
`table.py` picks the faces painted with a glowing palette cell and groups them: faces next to each other facing one
way, upright, make a window; a small knot facing every way makes a lamp (a torch, a lantern, a beacon).
