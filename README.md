# Tank Controller
Monitors outside temperature and enables tank heaters

## Hardware
- Raspberry Pi 4
- 2 x LED Metal Indicator Light (https://www.amazon.com/dp/B09L7W7HKL?ref_=ppx_hzsearch_conn_dt_b_fed_asin_title_1)
- Relay Module (https://www.amazon.com/dp/B0B1ZHXXXD?ref_=ppx_hzsearch_conn_dt_b_fed_asin_title_2)

## Operation
The controller reads the outside temperature from a sensor on the Victron Cerbo. If the temperature drops below a certain threshold, the controller activates the relay to turn on the tank heaters. The LED indicators show the status of the system: one for power and one for heater activation.

### Which Sensor the Thresholds Act On
The controller acts on the main sensor (`SensorVRMInstance`, the "Outside" RuuviTag, 34) while it's reading. In any round where it gives nothing, the controller also reads a fallback sensor (`FallbackSensorVRMInstance`, the "Tanks" RuuviTag, 33). `SensorName` and `FallbackSensorName` (`outside` and `tanks`) are what the status and log call them. A reading counts as current for two rounds: 2 × (`TempCheckIntervalMs` + 2 × the 10 second read timeout), plus 10 seconds a round while the DC system check is on (see [System LED](#system-led)), 180 seconds at the defaults, which rides out one round that misses it.

- Outside reading current: the thresholds act on it.
- Outside reading not current, Tanks current: the thresholds act on the Tanks reading, unchanged. The tank bay is usually warmer than outside, so this errs toward less heat.
- Neither current: there's nothing to act on, so the heat goes **on** and stays on until either sensor reads again, then the thresholds take over. Both sensors come through the Cerbo, so a Cerbo outage loses both.

Switching between sensors, and turning the heat on for want of a reading, happen when a reading goes stale, not only when the next round finishes, because a read that fails or hangs never produces one. Each is logged, and each relay change is recorded as a relay event like any other. When the service starts it waits for its first round of readings before falling back to heat, so a restart doesn't flick the heat on.

### System LED
The system (power) LED is on while the controller is reading its main sensor, and off after a failed read or when the control loop stops. While it's on, it **flashes** (half a second on, half off) whenever the Cerbo's "DC system", the value on its Overview, draws less than `DcSystemLowAmps` (18 by default). That's too little for the tank heaters to be running, so a flashing LED next to a lit heater LED means the heaters aren't getting power, as with a loose wire on the relay.

The current is the Cerbo's DC system power (Modbus TCP unit 100, register 860) over its battery voltage (register 840), read once a round after the temperature. The Cerbo reports a DC system only when "Has DC system" is turned on in its settings. If the read fails or there's no battery voltage, the LED stays steady and a warning is logged. Set `DcSystemLowAmps` to 0 to turn the check off.

## Monitoring and Configuration over MQTT
The service publishes heater status and thresholds to the MQTT broker set in the `Mqtt` section of `appsettings.json`, and accepts threshold changes and temporary overrides. `deploy.ps1` installs Mosquitto on the Pi, listening on port 1883 with anonymous access, so anyone on the network can read status, change thresholds and override the heater. Leave `Mqtt:Host` empty to turn MQTT off. Changes to the `Mqtt` section take effect after a restart.

| Topic (default prefix `rv/tank-controller`) | Direction | Retained | Payload |
|---|---|---|---|
| `rv/tank-controller/availability` | Published | Yes | `online`, or `offline` when the service stops or drops off |
| `rv/tank-controller/status` | Published | Yes | Status JSON, sent on every change and at least every 60 seconds |
| `rv/tank-controller/config` | Published | Yes | Current thresholds, e.g. `{"TempThresholdDegF":34,"TempThresholdOffDegF":34.5}` |
| `rv/tank-controller/config/set` | Subscribed | No | JSON with the thresholds to change |
| `rv/tank-controller/config/set/result` | Published | No | The outcome of each change: `{"success":…,"errors":[…],"config":{…}}` |
| `rv/tank-controller/override/set` | Subscribed | No | An override request: `{"requestId":…,"mode":…,"minutes":…}` |
| `rv/tank-controller/override/set/result` | Published | No | The outcome of each request: `{"requestId":…,"success":…,"errors":[…],"override":{…}}` |

Example status (times are UTC):
```json
{"asOf":"2026-09-14T01:20:00.12Z","currentTemperatureF":79.2,"temperatureSource":"tanks","temperatureReadAt":"2026-09-14T01:19:58.4Z","relayIsOn":false,"relayChangedAt":null,"monthlyOnHours":0,"monthlyOnPercent":0,"override":null}
```
`temperatureSource` is the sensor whose reading the controller is acting on, `outside` or `tanks` (see [Which Sensor the Thresholds Act On](#which-sensor-the-thresholds-act-on)), and `temperatureReadAt` is when that reading was taken. Both are `null` when neither sensor has a current reading, and the heat is then on. `currentTemperatureF` is the value of the reading in force, and while neither is current it stays at the last value, as it always has (`null` until a sensor has been read). Decide whether the controller is reading from `temperatureSource`, not from `currentTemperatureF`. `relayChangedAt` is when the relay last switched (`null` if it never has). `monthlyOnHours` and `monthlyOnPercent` cover the past 30 days. `override` is `null` while the thresholds are in charge, and during an override shows it, e.g. `{"mode":"on","startedAt":"2026-09-21T03:10:00Z","endsAt":"2026-09-21T07:10:00Z"}`.

To watch everything:
```
mosquitto_sub -h tank-controller -t 'rv/tank-controller/#' -v
```

### Changing Thresholds
Publish JSON to `rv/tank-controller/config/set` without the retain flag, using the same names as `rv/tank-controller/config`:
```
mosquitto_pub -h tank-controller -t rv/tank-controller/config/set -m '{"TempThresholdOffDegF":35}'
```
The heater turns on at or below `TempThresholdDegF` and off above `TempThresholdOffDegF`. Both must be numbers from -40 to 120, and `TempThresholdOffDegF` can't be below `TempThresholdDegF`. A change is all or nothing: if any value is invalid, nothing changes.

Valid changes are written to `appsettings.json`, keeping its comments, and take effect within a second. Applying them restarts the control loop, so a relay that is on switches off and, if it's still cold enough, straight back on. Don't set the retain flag. A retained change is applied only if the service is connected when it's sent. It then stays on the broker and is rejected each time the service reconnects, so it can't undo later changes, until you clear it with `mosquitto_pub -h tank-controller -t rv/tank-controller/config/set -r -n`. `deploy.ps1` keeps the thresholds currently on the Pi, so a deploy doesn't undo changes made over MQTT; pass `-ResetThresholds` to deploy the repo's values instead.

### Overriding the Thresholds
An override holds the heater on or off for a while, whatever the thresholds say, then hands it back to them. Publish JSON to `rv/tank-controller/override/set` without the retain flag:
```
mosquitto_pub -h tank-controller -t rv/tank-controller/override/set -m '{"requestId":"1","mode":"on","minutes":240}'
```
- `mode` is `on`, `off` or `auto`. `on` holds the heater on and `off` holds it off. `auto` ends any override at once and succeeds even when nothing is overridden.
- `minutes` is a whole number from 1 to 720, required for `on` and `off` and ignored for `auto`. Every override ends by itself at `endsAt` and the thresholds take over; there is no "forever".
- `requestId` is an optional string, echoed on `rv/tank-controller/override/set/result`, so the sender can match its result. The result's `override` is the override in force afterwards, or `null`. A refused request changes nothing and says why in `errors`.
- The freeze floor of 33°F can't be overridden. It's checked against the reading in force, which is the Tanks sensor's while the Outside sensor isn't reading. `off` is refused when that reading is at or below the floor, or when neither sensor has a current reading to show it isn't. An `off` override ends when the reading in force reaches 33°F, and the thresholds take over. It also ends when neither sensor has a current reading, and the heat then comes on.
- Starting, changing or ending an override switches the relay straight to its new state. Unlike a threshold change it doesn't touch `appsettings.json` or restart the control loop, so the relay doesn't drop in passing. Each relay change it causes is published in the status and recorded in the relay events like any other.
- Overrides are held in memory only. When the service stops or restarts, the override ends and the thresholds are in charge. An override does carry on through a threshold change, although the change's restart still switches the relay off briefly.

Don't set the retain flag. A retained request is applied only if the service is connected when it's sent. The next time the service connects it finds the request still on the broker, and refuses and clears it, so it can't take effect again long after it was sent.

## Connections

### Relay Module
| Raspberry Pi         | Relay Module |
|----------------------|--------------|
| GPIO 26 (Pin 37)    | IN (Signal)  |
| 5V (Pin 2)          | VCC          |
| GND (Pin 39)        | GND          |

> The relay is active low: writing `Low` to the GPIO pin turns the relay **on**, writing `High` turns it **off**.

### Power LED (System Running)
| Raspberry Pi         | LED            |
|----------------------|----------------|
| GPIO 24 (Pin 18)    | Anode (+)      |
| GND (e.g. Pin 20)   | Cathode (−)    |

### Heater LED (Heater Active)
| Raspberry Pi         | LED            |
|----------------------|----------------|
| GPIO 25 (Pin 22)    | Anode (+)      |
| GND (e.g. Pin 20)   | Cathode (−)    |

> GPIO 23 (Pin 16) on the current Pi is damaged and stuck low, so the heater LED uses GPIO 25. The pins are set by `SystemRunningLed`, `HeatOnLed` and `RelayGPIOPin` in `appsettings.json`.

## Example Project
See https://github.com/bgriggs/pi-temp-relay/tree/main/PiTempControlledRelay for an example connecting to Victron for the temperature and controlling a relay.