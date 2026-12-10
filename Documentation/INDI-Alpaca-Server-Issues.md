# INDI Alpaca Server: issues found

Server: `INDI Alpaca Server` 2.2.6 (`/management/v1/description`), API version 1, at 192.168.0.9:11111.
Devices: `LibCamera imx477-0` (camera/0), `Gemini EAF` (focuser/0), `EQMod Mount` (telescope/0).
Date of testing: 2026-12-10. Requests were sent with curl.

## 1. `PUT telescope/0/tracking` is accepted but has no effect

```
curl -X PUT http://192.168.0.9:11111/api/v1/telescope/0/tracking -d "ClientID=1&ClientTransactionID=2&Tracking=true"
-> {"ErrorNumber":0,"ErrorMessage":""}   (HTTP 200)
GET telescope/0/tracking -> Value:false   (still false after 12 s, also with Tracking=True)
```

- The mount was unparked first (`atpark=false`), and `cansettracking=true`.
- Directly through INDI the same switch works: `TELESCOPE_TRACK_STATE` `TRACK_ON`=On gives "Start Tracking (Sidereal)" and state Busy.
- After the Alpaca PUT, INDI `TELESCOPE_TRACK_STATE` stays `TRACK_OFF`=On, state Idle.
- The server reports success but never sends the INDI command. A failed or ignored set must return an error, not 0.

## 2. "Not implemented" uses the wrong error number (1025 instead of 1024)

```
GET telescope/0/canunpark -> {"ErrorNumber":1025,"ErrorMessage":"Method not implemented: canunpark"}
```

- ASCOM: `0x400` (1024) = NotImplemented, `0x401` (1025) = InvalidValue.
- The server uses 1025 for "not implemented" in many members (see item 3), so clients cannot tell "unsupported" from "invalid value".

## 3. Mandatory members that must not throw are not implemented (telescope/0)

- `canunpark` and `cansetpark` return an error. Every `Can*` property must always return true or false.
- `canfindhome` returns an error.
- `ispulseguiding` returns an error although `canpulseguide=true`. It must be implemented when `CanPulseGuide` is true.
- `trackingrates` and `trackingrate` return an error although `cansettracking=true`.
- `siderealtime` and `utcdate` return an error.
- `aperturearea` and `focallength` return an error. This is allowed by the spec but unhelpful, because the INDI `TELESCOPE_INFO` property provides both.

## 4. HTTP status for device errors is 400

```
GET telescope/0/canunpark -> HTTP/1.1 400 Bad Request, "Connection: close", body: {"ErrorNumber":1025,...}
```

- The Alpaca API returns HTTP 200 with `ErrorNumber`/`ErrorMessage` for ASCOM exceptions.
- 400 is meant for malformed requests, and 500 for unexpected server failures.

## 5. Missing-parameter error uses an undefined error number

```
GET telescope/0/axisrates -> {"ErrorNumber":1,"ErrorMessage":"Missing Axis parameter","Value":[]}
```

- This should be an HTTP 400 for a missing parameter.
- `ErrorNumber` 1 is not in the ASCOM range, and `Value` should not be sent together with an error.

## 6. Camera state stuck at "Exposing" while idle (camera/0)

```
GET camera/0/camerastate    -> Value:2 (Exposing), repeated over several seconds, no exposure running
GET camera/0/percentcompleted -> 100.0
GET camera/0/imageready     -> false
```

- Expected `0` (Idle) when no exposure is running.
- An earlier aborted exposure from another client may have left this state, so please check that the state is reset after an abort or after completion.

## 7. Not reproducible, low priority: HTTP 400 with an empty body

- One batch of about 30 GET requests from PowerShell `Invoke-RestMethod`, with `?ClientID=1&ClientTransactionID=1`, returned HTTP 400 with an empty body.
- The same URLs with curl, and later with PowerShell, returned 200.

## What works

- `connected`, `atpark`, `tracking` (read), `slewing`, `rightascension`, `declination`, `sideofpier`, `sitelatitude`, `sitelongitude`.
- `unpark`, `park`, `moveaxis` (axis 1, rate 0.05, then rate 0); `slewing` follows the move.
- Camera metadata: pixel size 1.55 µm, 4056x3040, gain 1-22, exposure 0.00011-694 s.
- The focuser reports error 1031 "not connected" while disconnected, which is correct.
