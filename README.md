# Tank Controller
Monitors outside temperature and enables tank heaters

## Hardware
- Raspberry Pi 4
- 2 x LED Metal Indicator Light (https://www.amazon.com/dp/B09L7W7HKL?ref_=ppx_hzsearch_conn_dt_b_fed_asin_title_1)
- Relay Module (https://www.amazon.com/dp/B0B1ZHXXXD?ref_=ppx_hzsearch_conn_dt_b_fed_asin_title_2)

## Operation
The controller connects with Victron Cerbo generic sensors to monitor the outside temperature. If the temperature drops below a certain threshold, the controller activates the relay to turn on the tank heaters. The LED indicators show the status of the system: one for power and one for heater activation.

## Monitoring and Configuration over MQTT
The service publishes heater status and thresholds to the MQTT broker set in the `Mqtt` section of `appsettings.json`, and accepts threshold changes. `deploy.ps1` installs Mosquitto on the Pi, listening on port 1883 with anonymous access, so anyone on the network can read status and change thresholds. Leave `Mqtt:Host` empty to turn MQTT off. Changes to the `Mqtt` section take effect after a restart.

| Topic (default prefix `rv/tank-controller`) | Direction | Retained | Payload |
|---|---|---|---|
| `rv/tank-controller/availability` | Published | Yes | `online`, or `offline` when the service stops or drops off |
| `rv/tank-controller/status` | Published | Yes | Status JSON, sent on every change and at least every 60 seconds |
| `rv/tank-controller/config` | Published | Yes | Current thresholds, e.g. `{"TempThresholdDegF":34,"TempThresholdOffDegF":34.5}` |
| `rv/tank-controller/config/set` | Subscribed | No | JSON with the thresholds to change |
| `rv/tank-controller/config/set/result` | Published | No | The outcome of each change: `{"success":…,"errors":[…],"config":{…}}` |

Example status (times are UTC):
```json
{"asOf":"2026-09-14T01:20:00.12Z","currentTemperatureF":79.2,"relayIsOn":false,"relayChangedAt":null,"monthlyOnHours":0,"monthlyOnPercent":0}
```
`currentTemperatureF` is the last reading (`null` until the sensor has been read), and `relayChangedAt` is when the relay last switched (`null` if it never has). `monthlyOnHours` and `monthlyOnPercent` cover the past 30 days.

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