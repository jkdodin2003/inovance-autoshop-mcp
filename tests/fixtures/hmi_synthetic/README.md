# HMI synthetic fixture

`project/` is a synthetic H5U project (`HmiFixture.hcp`, generated via the repository's own
`autoshop_create_project` / `autoshop_upsert_structs` / `autoshop_upsert_variables` CLI tools).
It contains struct `ST_HmiProbe` and global table `MainVar` with 14 declarations covering
BOOL / INT / DINT / REAL / STRING<18>, 1-D and 2-D arrays, a struct and an array of structs.

`project/VarNameAndAddr.csv` was produced by compiling this synthetic project in AutoShop 4.12.0.3
on a hidden desktop (F7 compile). `MainVar_native.csv` is the unmodified output of AutoShop's native
"导出为HMI变量" dialog for table `MainVar` on that compiled project (62 data rows).

Live tests use `AUTOSHOP_HMI_SYNTH_FIXTURE=<this directory>`; the test copies `project/` to a
temporary directory and never mutates these files. `CrossTable.crs` was removed because it embedded
the temporary build path and is not required for export or variable upsert readback.
