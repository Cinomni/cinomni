# Usenet archive fixtures

Real archives for the tests that run par2, lsar and unar (`UsenetToolsIntegrationTests`). They were
written once with WinRAR 7 (`Rar.exe`), which no test machine needs:

- `Film.part1.rar` to `Film.part4.rar`: one RAR 5 archive in four volumes of 16 KiB, stored
  (`-ma5 -m0 -v16k`), holding `Film.mkv`: 49,152 bytes from Python's `random.Random(20261210)`
  (`getrandbits(8)` per byte), SHA-256 `01fc1c2ce40dba4ddec6e3a1d474c01c020167689f14208dadd4c36613a4ac76`.
- `Locked.rar`: a RAR 5 archive whose data is encrypted (`-p`), holding a 96-byte `Film.mkv`.

The par2 recovery data is not stored here: the tests create it with par2 itself, then damage a volume.
