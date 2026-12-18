# MEVD17.2.G capture implementation checklist

This checklist covers the first-flash capture `DME/bmw-ecu-archive/bootmod3_dumps/bm3unlock_flash_cs.pcapng` in `s55_bins_stock` and the additional capabilities discussed in its companion `UNLOCK_AND_FLASH.md`. The capture's SHA-256 is `c14c954947d54f81f6b4ba1887d07649fcf63e0fca179e95d21e9a29759d22ba`.

**Release status:** diagnostics, standalone maintenance, package inspection, and the update coordinator exist. The production firmware installer and bootmod3 authorizers are absent, and no physical bench has been qualified. The [loopback installer](../../tests/BmwCoder.DmeFlasher.Tests/UpdateSimulator.Firmware.cs) uses synthetic signed artifacts, fictional routines, and virtual segment slots.

| Mark | Meaning |
| --- | --- |
| ✅ | Implemented at the stated layer: CLI, shared BimmerOSS code, or `BmwCoder.DmeFlasher` library. This is not a physical qualification claim. |
| 🧪 | Implemented and exercised only in the synthetic loopback installer. |
| ◐ | Partially implemented; the limitation is recorded. |
| ⬜ | No implementation for the recorded step. |
| — | Background traffic, ECU-internal behavior, or a reference observation. |

## 1. Capture and transport checklist

| Observed step or traffic class | Count / evidence | Status in BimmerOSS |
| --- | ---: | --- |
| DHCP Discover traffic | 65 packets; no DHCP replies in this recording | — Background network setup, handled outside the flasher. |
| LLDP | 1 packet | — Background link discovery. |
| ENET vehicle-identification query and gateway reply | 1 UDP broadcast query and 1 unicast reply, port `6811` | ✅ Shared `gateways` command sends discovery and decodes optional `DIAGADR`, `BMWMAC`, and `BMWVIN` fields into CLI JSON (`diag_addr`, `mac`, `vin`). |
| First HSFZ connection | TCP `6801`; already open when recording begins (`t=0.998–262.140s`); 1,154 diagnostic requests | ✅ Shared live HSFZ client. |
| Close first connection and open a fresh TCP connection | First stream ends with a TCP reset (`RST,ACK`) at `t=262.171s`; UDP discovery runs at `t=263.577s`; second stream opens (`SYN`/`SYN,ACK`) at `t=264.037s` and carries 192 diagnostic requests (`t=264.397–793.479s`) | ✅ Shared reconnect. The coordinator reconnects to the selected gateway; it does not rerun UDP discovery automatically. |
| HSFZ diagnostic messages | 1,346 tester requests; 1,437 ECU replies | ✅ Shared framing and address routing. |
| Gateway ACK | 1,346 HSFZ ACK frames | ✅ ACK is tracked separately from UDS completion. |
| UDS pending replies | 50 `NRC 78` frames | ✅ A correlated pending response extends the response window within an overall deadline. |
| TCP acknowledgements, receive-side framing, and keepalive probes | 7,489 TCP packets overall, including 464 one-byte probes excluded from application reassembly | ✅ TCP and partial/coalesced HSFZ frames are handled on live sockets. ⬜ The app does not import or reassemble raw PCAP TCP. |
| Outbound TSO capture records | 992 IPv4 TCP records with a zero total-length field | — Capture representation. The offline audit used captured length for those records; the live socket reader does not see IPv4 headers. |
| UDS `TesterPresent` during this capture | No requests observed | — Capture observation. Shared UDS supports `TesterPresent`; a production flash keepalive policy is unqualified. |
| Tester, gateway, DME, EKPS, FEM, and functional addressing | Observed on tester requests or in ECU replies | ✅ Shared HSFZ addresses, functional routing, and standalone `dme wake` (`0x40`). |

Audit: **7,557 packet records over 795.481899 seconds**. After TCP sequence reassembly, the two bidirectional streams contain **4,129 HSFZ frames**: 1,346 requests + 1,346 ACKs + 1,437 UDS replies. The UDS replies are 1,355 positive, 50 pending, and 32 other negative replies. The packet total includes 67 UDP packets and the single LLDP frame. Packet count, HSFZ frame count, and UDS request count are separate measurements.

## 2. Complete UDS request ledger

This is an inventory of request classes, not an ordered command script. Every tester request is assigned to one row, including repetition, rejected probes, and traffic before and after the update. Each row gives the count and implementation status for that step. Protected authorization and bootloader exchanges are accounted for in aggregate; no seeds, responses, firmware bytes, or address-based measurement definitions are included.

| ID | Observed tester request class | Requests | Observed result / implementation |
| --- | --- | ---: | --- |
| U01 | Gateway VIN read (`F190`) | 188 | All positive. ✅ Coordinator reads and compares gateway and DME VIN. The periodic idle polling seen here is not an update step in BimmerOSS. |
| U02 | DME SVK read (`F101`) | 11 | All positive (`57` B × 7 full inventory; `49` B × 4 during bootloader/pre-coding state). ✅ `dme inventory`, including app/boot state, SGBM entries, and empty application slots. The fingerprint is checked by its separate maintenance action. |
| U03 | DME active diagnostic session read (`F186`) | 3 | All positive. ✅ `dme inventory` and session readback checks. |
| U04 | DME manufacturing date read (`F18B`) | 3 | All positive. ✅ `dme inventory`. |
| U05 | DME auxiliary DID read (`4098`) | 5 | All rejected with `NRC 31`. ⬜ No dedicated use in the flasher. The trace does not establish a successful measurement from this DID. |
| U06 | DME time-limited coding block read (`3300`) | 1 | Positive (`36` B). ⬜ No dedicated `3300` read in the flasher backup or restore. There is no `3300` write in the capture or in automatic restore. |
| U07 | DME coding check stamp read (`37FE`) | 1 | Positive (`7` B readback immediately after `2E 37FE`). ✅ Backup and restore readback. |
| U08 | Enter default session (`10 01`) | 8 | All positive: 6 DME, 2 EKPS. ✅ Library session rules and return-to-default handling in mode cleanup. |
| U09 | Enter programming session (`10 02`) | 3 | DME: 3 positive, 2 additional pending replies (`t=41.12s`). ⬜ No production programming-session entry in the installer. ✅ The transition rules are modeled. |
| U10 | Enter extended session (`10 03`) | 13 | 11 DME requests and 2 EKPS requests. The trace contains 8 positive and 3 negative terminal replies (`NRC 22` at `t=72.01–72.07s`) for this class; two DME requests after `10 01` (`t=57.19s`, `t=72.25s`) received no reply and were retried 1 s later. ✅ Standalone maintenance enters and reads back the extended session. |
| U11 | Enter coding session (`10 41`) | 1 | Positive. ◐ Restore verifies the session established by its injected authorizer; production entry/authorization is unimplemented. |
| U12 | Hard reset (`11 01`) | 4 | 3 DME, 1 EKPS; 4 positive and 1 additional pending reply (EKPS). ✅ Standalone DME and EKPS reset with reconnect/inventory/session readback. ⬜ Captured paired-reset sequence. |
| U13 | Configure a dynamic DID (`2C 02 F301`) | 16 | All rejected with `NRC 31` (`11`-byte request). ⬜ Capture-only diagnostic probe; the flasher does not send these definitions. |
| U14 | Clear one dynamic DID definition (`2C 03 F301`) | 16 | All positive. ⬜ Capture-only dynamic-DID maintenance. |
| U15 | DME fault information query (`19 21`) | 1 | Rejected with `NRC 12`. ⬜ The flasher does not issue this subfunction; primary memory snapshots use a different read. |
| U16 | FEM wake routine (`31 01 1001`, opt `0A 0A 43`, module `0x40`) | 1 | Positive (`1` B result, no pending reply). ✅ Standalone `dme wake` (`WakeFemAsync`). ⬜ Automatic FEM wake in the update coordinator. |
| U17 | Read specific SWE development info (`31 01 0205`, opt `8` B) | 4 | All positive (`256` B × 3, `81` B × 1); 2 during initial identification and 2 during final readback. ✅ `dme development-info`. It is not automatically repeated at the end of coordinator jobs. |
| U18 | Select flash energy mode (`31 01 0F0C`, mode `03`) | 4 | 3 DME, 1 EKPS; 3 positive, 1 `NRC 22` (DME after `FF01`), and 1 pending (EKPS). ✅ Standalone `energy-mode`, with independent readback when qualified. ⬜ Automatic live programming preparation. |
| U19 | Exit energy/flash mode (`31 01 0F0C`, mode `00`) | 4 | 3 DME, 1 EKPS; all positive, with 2 additional pending replies (EKPS). ✅ Standalone mode exit and independent coordinator cleanup on both modules. |
| U20 | Set extended operating mode (`31 01 1003`, mode `01`) | 4 | 3 DME, 1 EKPS; 3 positive and 1 `NRC 22` (DME after `FF01`). ✅ Standalone `operating-mode`. ⬜ Exact automatic preparation sequence. |
| U21 | Restrict normal communications (`28 01 01`) | 4 | 3 DME, 1 EKPS; 2 positive and 2 `NRC 11` (DME after reset/verify). ✅ Standalone `communication` on an isolated bench. ⬜ Automatic sequencing during updates. |
| U22 | Disable DTC logging (`85 02`) | 4 | 3 DME, 1 EKPS; 2 positive and 2 `NRC 11` (DME after reset/verify). ✅ Standalone `dtc-logging`. ⬜ Automatic sequencing during updates. |
| U23 | Protected programming (`27 11/12` × 3 pairs) and coding (`27 01/02` × 1 pair) authorization exchanges | 8 | 8 positive and 1 additional pending reply (`27 02`) in aggregate. ◐ Pluggable `SecurityAccessClient`, `ISecurityAccessKeyProvider`, `IProgrammingSessionAuthorization`, `ICodingSessionAuthorization`, and explicit `NotSupportedException` stubs exist (`SecurityAccessStubs.cs`). ⬜ No production bootmod3 authorizer or captured-response replay path. 🧪 Injected coding authorization and `0x27` exchange tests. |
| U24 | Write programming fingerprint (`2E F15A`, `13` B) | 3 | All positive. ✅ Standalone `fingerprint` with SVK readback; not automatically written per programming phase. |
| U25 | Request a firmware erase (`31 01 FF00`, opt `6` B) | 4 | 4 positive finals (`1` B result) and 18 pending replies. 🧪 Synthetic erase/deadline handling. ⬜ Real MEVD17.2.G erase wiring. |
| U26 | Request segment download (`34`, `dfi=00`, `alfi=44`) | 10 | All positive; negotiated `maxBlockLen=4094` (`4,092` payload bytes/block). 🧪 Virtual slot download and negotiated block length on loopback. |
| U27 | Transfer firmware data blocks (`36`) | 999 | All positively acknowledged; **4,061,952 data bytes** (1-based sequence counter, mod-256 rollover). 🧪 Segment-local counter, rollover, acceptance accounting, and interruption handling over loopback. |
| U28 | Exit segment transfer (`37`) | 10 | All positive. 🧪 Loopback exit requires all declared bytes to be accepted. |
| U29 | Request SWE memory verification (`31 01 0202`, opt `8` B) | 3 | 3 positive finals (`1` B result) and 3 pending replies. 🧪 Synthetic signature/digest verification. ✅ The coordinator requires successful verification evidence. ⬜ Real BMW routine in a production installer. |
| U30 | Request firmware dependency verification (`31 01 FF01`) | 2 | 2 positive finals (`1` B result) and 1 pending reply. 🧪 Synthetic dependency verification. ✅ The coordinator requires its separate success result. ⬜ Real BMW routine in a production installer. |
| U31 | Write DME VIN (`2E F190`, `17` B) | 1 | Positive. ✅ Standalone `vin` verifies the same known vehicle before and after the write. It is not an automatic finalization step. |
| U32 | Write ordinary coding block (`2E 3320`, `45` B) | 1 | Positive. ✅ Library restores/readbacks the original backup block. 🧪 Authorization is simulated. |
| U33 | Write CAFD ID (`2E 3350`, `8` B) | 1 | Positive. ✅ Library restores/readbacks the original CAFD. 🧪 Authorization is simulated. |
| U34 | Write coding signature (`2E 3351`, `132` B) | 1 | Positive. ✅ Library restores/readbacks the original signed snapshot. ⬜ Generation of new NCD signatures. |
| U35 | Activate and verify coding (`31 01 0F01`) | 1 | Positive (`1` B result) after 1 pending reply. ✅ Library requires ECU activation success; rejected signature/activation cases are tested. |
| U36 | Write coding check stamp (`2E 37FE`, `7` B) | 1 | Positive. ✅ Library writes and reads back the saved stamp after successful activation and checks the VIN binding. |
| U37 | Functional primary fault clear (`14 FF FF FF` → `0xDF`) | 1 | 23 positive finals, 15 pending replies, and 1 pending-only responder (`0x63`). ✅ Standalone `clear-faults` preserves pre-clear evidence and reports missing or nonfinal responders; not automatic. |
| U38 | Functional secondary fault-memory clear (`31 01 0F06` → `0xDF`) | 1 | 21 positive finals, 1 `NRC 21` (`0x63`), and 4 pending replies. ✅ Separate standalone `clear-secondary-faults` with per-ECU results; not automatic. |
| | **Total tester UDS requests** | **1346** | All reassembled tester requests are represented above. |

### Transfer accounting

| Captured transfer item | Checklist result |
| --- | --- |
| Bootloader, program, and calibration traffic | 34 bootloader blocks / 130,560 bytes across the two observed images; 836 program blocks / 3,407,360 bytes; 129 calibration blocks / 524,032 bytes. ✅ Package geometries are checked offline. 🧪 Full and calibration-only jobs are exercised on loopback. |
| Ten segment downloads and ten exits | All `34` use `dfi=00`, `alfi=44`, and negotiated `maxBlockLen=4094`. Segments: (1) `64,512` B / 16 blocks / tail `3,132` B (`t=52.84s`, 1.92 s); (2) `768` B / 1 block (`t=54.80s`, 0.08 s); (3) `64,512` B / 16 blocks / tail `3,132` B (`t=69.73s`, 1.93 s); (4) `768` B / 1 block (`t=71.71s`, 0.08 s); (5) `1,440,768` B / 353 blocks / tail `384` B, rollover to seq `97` (`t=121.44s`, 42.34 s); (6) `768` B / 1 block (`t=163.81s`, 0.08 s); (7) `1,965,056` B / 481 blocks / tail `896` B, rollover to seq `225` (`t=163.92s`, 57.64 s); (8) `768` B / 1 block (`t=221.59s`, 0.08 s); (9) `523,264` B / 128 blocks / tail `3,580` B (`t=232.82s`, 15.37 s); (10) `768` B / 1 block (`t=248.26s`, 0.08 s). ✅ The parser keeps segments and gaps separate. |
| Block payload limit and shorter blocks | 989 blocks carried 4,092 bytes; the other 10 carried 384 × 1, 768 × 5, 896 × 1, 3,132 × 2, and 3,580 × 1 bytes. 🧪 Loopback verifies negotiation, segment-local counter restart, rollover, shorter tail blocks, and rejection of incorrect echoed counters at its synthetic limit. The captured BMW wire limit is not production-qualified. |
| Late reply or interrupted exchange | ✅ Transport waits for the final outcome; a gateway ACK does not accept a block. 🧪 Tests inject silent, unrelated, and continuously pending responses and drop the connection mid-segment. There is no automatic erase retry. ⬜ A production erase timing policy of at least 60 seconds is not wired. |

## 3. Ordered capture workflow checklist

Every step below is listed in the chronological order observed in `bm3unlock_flash_cs.pcapng` (stream 1 `t=0.998–262.140s`, UDP discovery `t=263.577s`, stream 2 `t=264.397–793.479s`). Protected authorization exchanges and bootloader payloads are summarized without seeds, responses, firmware bytes, or memory-address measurement definitions.

| Step | Time (s) | Module | Observed UDS/transport step | Status in BimmerOSS |
| --- | ---: | --- | --- | --- |
| 1 | 1.00–35.42 | ZGW (`0x10`) | Idle VIN polling: 12× `22 F190` (U01) | ✅ VIN readback exists; idle polling omitted by design. |
| 2 | 35.42 | FEM (`0x40`) | FEM wake routine: `31 01 1001` opt `0A 0A 43` → pos `1` B (U16) | ✅ Standalone `dme wake`. ⬜ Automatic in coordinator. |
| 3 | 35.43 | DME (`0x12`) | Read SVK: `22 F101` → `57` B (U02) | ✅ `dme inventory`. |
| 4 | 35.50–35.91 | EKPS (`0x17`) | Prepare EKPS: `10 03` → `31 01 0F0C 03` (1× `NRC 78`) → `85 02` → `28 01 01` → `31 01 1003 01` → `10 01` → `10 03` (U08, U10, U18, U20–U22) | ✅ Individual primitives exist. ⬜ Automatic grouped EKPS preparation. |
| 5 | 35.91–36.56 | DME (`0x12`) | Identify DME & probe measurement DIDs: `22 F186`, 4× (`2C 03 F301` + `2C 02 F301` [`NRC 31`]), `22 F101` (`57` B), `31 01 0205` (`256` B), `22 4098` (`NRC 31`), `22 F18B`, 2× (`2C 03 F301` + `2C 02 F301` [`NRC 31`]), `31 01 0205` (`81` B) (U02–U05, U13–U14, U17) | ✅ `F101`, `F186`, `F18B`, `0205`. ⬜ `4098` and `2C F301` probes. |
| 6 | 40.81–41.12 | DME (`0x12`) | Prepare DME: `10 03` → `31 01 0F0C 03` → `85 02` → `28 01 01` → `31 01 1003 01` → `10 01` → `10 03` → `22 F101` (`57` B) (U02, U08, U10, U18, U20–U22) | ✅ Individual primitives exist. ⬜ Automatic grouped DME preparation. |
| 7 | 41.12–54.94 | DME (`0x12`) | Bootloader pass 1 (unverified): `10 02` (2× `NRC 78`) → `27 11/12` → `2E F15A` → `31 01 FF00` (3× `NRC 78`, 11.3 s) → Seg 1 (`64,512` B) + Seg 2 (`768` B) → `11 01` hard reset (U09, U12, U23–U28) | 🧪 Loopback bootloader flow. ⬜ Live first-time pass 1 / verification bypass. |
| 8 | 56.94–58.29 | DME (`0x12`) | Post-reset re-prepare: `10 03` → `31 01 0F0C 03` → `85 02` (`NRC 11`) → `28 01 01` (`NRC 11`) → `31 01 1003 01` → `10 01` → `10 03` (no reply) → 1 s later `10 03` → `22 F101` (`49` B) (U02, U08, U10, U18, U20–U22) | ◐ SVK decodes boot state. ⬜ Automatic post-reset re-preparation & `10 03` retry. |
| 9 | 58.29–72.01 | DME (`0x12`) | Bootloader pass 2 (verified): `10 02` → `27 11/12` → `2E F15A` → `31 01 FF00` (3× `NRC 78`, 11.3 s) → Seg 3 (`64,512` B) + Seg 4 (`768` B) → `31 01 0202` (1× `NRC 78`) → `31 01 FF01` (1× `NRC 78`) (U09, U23–U30) | 🧪 Loopback verified BTLD. ⬜ Live pass 2 wiring. |
| 10 | 72.01–73.35 | DME (`0x12`) | Transition to application flash: 3× `10 03` (`NRC 22`) → `31 01 0F0C 03` (`NRC 22`) → `85 02` (`NRC 11`) → `28 01 01` (`NRC 11`) → `31 01 1003 01` (`NRC 22`) → `10 01` → `10 03` (no reply) → 1 s later `10 03` → `22 F101` (`49` B) (U02, U08, U10, U18, U20–U22) | ✅ Session rule (`10 02` → `10 01` → `10 03`) modeled. ⬜ Automatic live sequence. |
| 11 | 73.35–225.39 | DME (`0x12`) | Program (`SWFL`) flash: `10 02` → `27 11/12` → `2E F15A` → `31 01 FF00` (10× `NRC 78`, 48.0 s) → Seg 5 (`1,440,768` B) + Seg 6 (`768` B) + Seg 7 (`1,965,056` B) + Seg 8 (`768` B) → `31 01 0202` (1× `NRC 78`, 3.7 s) (U09, U23–U29) | 🧪 Loopback program flash. ⬜ Live DME authorization & erase/transfer/verify. |
| 12 | 225.39–249.03 | DME (`0x12`) | Calibration flash & dependency check: `31 01 FF00` (2× `NRC 78`, 7.4 s) → Seg 9 (`523,264` B) + Seg 10 (`768` B) → `31 01 0202` (1× `NRC 78`, 0.6 s) → `31 01 FF01` (U25–U30) | 🧪 Loopback calibration flash. ⬜ Live calibration erase/transfer/verify. |
| 13 | 249.03–249.11 | DME (`0x12`) | Finalize firmware: `2E F190` (`17` B VIN write) → `11 01` hard reset (U12, U31) | ✅ Standalone `vin` and `reset`. ⬜ Automatic VIN write + reset. |
| 14 | 251.11–251.36 | DME (`0x12`) | Pre-coding exit & check: `10 01` → `31 01 0F0C 00` → `22 F101` (`49` B) → `10 01` → `10 03` → `31 01 0F0C 00` → `22 F101` (`49` B) (U02, U08, U10, U19) | ◐ Coordinator exits mode after coding attempt. |
| 15 | 251.36–251.86 | DME (`0x12`) | Coding restore: `10 41` → `27 01/02` (1× `NRC 78`) → `22 3300` (`36` B) → `2E 3320` (`45` B) → `2E 3350` (`8` B) → `2E 3351` (`132` B) → `31 01 0F01` (1× `NRC 78`) → `2E 37FE` (`7` B) → `22 37FE` (`7` B readback) (U06–U07, U11, U23, U32–U36) | ✅ Restore/readback of `3320`/`3350`/`3351`/`0F01`/`37FE`. ◐ Production coding auth absent. ⬜ `3300` read. |
| 16 | 251.86–257.44 | EKPS (`0x17`), DME (`0x12`) | Paired reset & flash-mode exit: EKPS `11 01` (1× `NRC 78`) → 3 s → `10 01` → `31 01 0F0C 00` (1× `NRC 78`); DME `11 01` → 2 s → `10 01` → `31 01 0F0C 00` → `22 F101` (`57` B) → `22 F186` → `22 4098` (`NRC 31`) (U02–U03, U05, U08, U12, U19) | ✅ Independent mode exit; standalone DME and EKPS reset. ⬜ Paired-reset sequence. |
| 17 | 258.10–261.22 | Functional (`0xDF`), DME (`0x12`) | Fault clears & probe: `14 FF FF FF` (23 pos, 15 pend, 1 pend-only `0x63`), DME `19 21` (`NRC 12`), `31 01 0F06` (21 pos, 1 `NRC 21`, 4 pend) (U15, U37–U38) | ✅ Standalone `clear-faults` and `clear-secondary-faults`. ⬜ `19 21` probe; not automatic. |
| 18 | 261.29–262.17 | DME (`0x12`) | Post-flash readback (Stream 1): `22 F101` (`57` B), 4× `2C F301` clear/define, `22 F101` (`57` B), `31 01 0205` (`256` B), `22 4098` (`NRC 31`), `22 F18B`, `2C F301` clear/define, late `0x63` `14` `NRC 78`, then TCP `RST,ACK` (U02, U04–U05, U13–U14, U17) | ✅ `F101`, `F18B`, `0205`. ⬜ `4098`, `2C F301`, automatic final dev-info. |
| 19 | 263.58–265.24 | UDP `6811`, DME (`0x12`) | Rediscover & reconnect (Stream 2): UDP broadcast/unicast `6811` → TCP `SYN`/`SYN,ACK` → 4× `2C F301` clear/define, `22 F101` (`57` B), `31 01 0205` (`256` B), `22 4098` (`NRC 31`), `22 F18B`, `2C F301` clear/define, `22 F186`, `22 4098` (`NRC 31`) (U02–U05, U13–U14, U17) | ✅ Reconnect & `gateways` discovery with decoded `diag_addr`/`mac`/`vin`. ⬜ Automatic UDP rediscovery on reconnect. |
| 20 | 268.07–793.48 | ZGW (`0x10`) | Post-flash idle VIN polling: 176× `22 F190` (U01) | ✅ VIN readback exists; idle polling omitted by design. |

## 4. Companion-reference checks outside this capture

| Requirement or reference item | Status |
| --- | --- |
| Check programming preconditions (`0203`) and programming power (`0206`) | ✅ Diagnostic commands and coordinator preflight. Neither request occurred in this PCAPNG; they are separate design requirements from the companion notes. |
| Confirm fresh measured voltage before programming | ✅ Library accepts and checks a measurement from a configured source. ⬜ No production measurement source or physical qualification. An ECU charging-state result does not substitute for measured voltage. |
| Validate `HWEL`/`BTLD`/`SWFL`, package identity, segment layout, signature of the qualification manifest, and content hashes | ✅ Offline package checks and library preflight. The qualification signature and synthetic fixture signatures are separate from BMW SWE authenticity. |
| Read SWE descriptor identity, DevInfo, and checksum field | ✅ Offline. ⬜ Recompute the BMW checksum or cryptographically authenticate the OEM SWE offline. |
| Programming-to-extended via default | ✅ Session rules and mode-exit recovery. ⬜ Live programming-session sequencing. ECU-internal pump and permanent-DTC behavior remains reference information. |
| Re-enable DTC logging and restore normal communication | ✅ Individually available. These enable/restore requests were not observed in the first-flash PCAPNG and are not automatic coordinator actions. |
| Backup `3320`, `3350`, `3351`, and `37FE` automatically before programming | ✅ Encrypted same-vehicle backup and hash bound to the operation journal. The complete pre-flash read set was not observed on the wire in this capture. |
| Never write time-limited `3300` during restore | ✅ Automatic restore omits it. ⬜ No separate 10-operating-hour write path or permanent lock command. |
| SWT session and VIN-bound FSC handling | ◐ Session ID recognized. ⬜ No SWT/FSC management. |
| Three-way Power Class check and runtime transmission detection | ⬜ No runtime Power Class reconciliation, transmission monitoring, or variant-based programming decision. Offline artifact comparison remains available. |
| Subsequent `bm3_flash_cs_revmatch.pcapng` calibration-only flow | 🧪 Calibration-only coordinator coverage skips BTLD and PST. This second capture is reference material here; its packet-by-packet contents were not included in the U01–U38 totals. |
| Detect older versus hardened bootloaders and use bench recovery when needed | ◐ The journal distinguishes a responding bootloader, an unknown ECU state, and a bootloader operation requiring bench assessment. ⬜ No live eligibility classifier, physical bench installer, or TriCore BSL. |
| Keep signing pluggable and production key material outside the project | ✅ Installer and coding-authorization boundaries, and a synthetic TCP/UDP test path. ⬜ The permitted production signing adapter, new NCD signing, and physical qualification are pending. |

## Implementation evidence

- [CLI diagnostics, maintenance and capabilities](../../tools/BmwCoder.Cli/DmeCommand.cs)
- [Package metadata and segment checks](Packages/SweLayoutReader.cs) and [package approval](Operations/ProgrammingPreflight.cs)
- [Coordinator and final readback](Operations/AuthorizedUpdateCoordinator.cs), [firmware evidence](Operations/FirmwareAcceptance.cs), and [persistent operation report](Operations/OperationJournal.cs)
- [Maintenance commands and independent cleanup](Operations/MaintenanceService.cs), [coding backup](Coding/CodingBackup.cs), and [coding restore](Coding/CodingRestore.cs)
- [Loopback test cases](../../tests/BmwCoder.DmeFlasher.Tests/UpdateCoordinatorTests.cs) and [synthetic firmware ECU](../../tests/BmwCoder.DmeFlasher.Tests/SyntheticFirmwareEcu.cs)

The audit used the original PCAPNG rather than treating the companion notes' timeline as a complete transcript. In particular, it accounts for dynamic-DID define/clear traffic, rejected `4098` reads, the rejected fault-information probe, repeated session and mode requests, per-module functional responses, and the unrelated network traffic surrounding the update.
