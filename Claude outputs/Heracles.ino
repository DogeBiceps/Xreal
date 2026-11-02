// Heracles v1 – stand/sit via app (HC-06 Bluetooth, Arduino Mega)
// Combined from the latest version in the chat "Quadruped servo control with sequential positioning".
// Commands from the app are sent as frames: <S> = stand, <D> = sit / lie down.
//
// Telemetry to the app (same frame format, every 3 seconds and whenever the state changes):
//   <B:72>          battery in percent (median of readings on A8)
//   <A:SITTING>     what Heracles is doing: SITTING / STANDING_UP / STANDING / SITTING_DOWN
// The app (HeraclesBluetooth.cs) shows them in the HUD at the top of the glasses.

#include <Servo.h>

const int servoPins[12] = {
  2, 3, 4,     // Front Right: bottom, middle, top
  5, 6, 7,     // Front Left:  bottom, middle, top
  8, 9, 10,    // Rear Right:  bottom, middle, top
  11, 12, 13   // Rear Left:   bottom, middle, top
};

const char* servoNames[12] = {
  "FR_bottom", "FR_middle", "FR_top",
  "FL_bottom", "FL_middle", "FL_top",
  "RR_bottom", "RR_middle", "RR_top",
  "RL_bottom", "RL_middle", "RL_top"
};

// LIE DOWN / START / POWER-OFF pose
const int layAngles[12] = {
  180, 0,   70,    // FR: bottom, middle, top
  0,   145, 100,   // FL: bottom, middle, top
  180, 90,  95,    // RR: bottom, middle, top
  0,   130, 100    // RL: bottom, middle, top
};

// STAND pose
// CHECK: there are two versions in the chat. This one is from the Bluetooth version.
// The balance version used FR top 80, FL bottom 80, RL top 102.
const int standAngles[12] = {
  100, 10,  70,    // FR: bottom, middle, top
  75,  120, 100,   // FL: bottom, middle, top
  95,  110, 90,    // RR: bottom, middle, top
  95,  110, 105    // RL: bottom, middle, top
};

// Joint groups split into front / rear. Order in each pair: {Right, Left}
const int topRear[2]     = {8, 11};
const int topFront[2]    = {2, 5};
const int middleRear[2]  = {7, 10};
const int middleFront[2] = {1, 4};
const int bottomRear[2]  = {6, 9};
const int bottomFront[2] = {0, 3};

Servo servos[12];
int currentAngles[12];
int activeTargets[12];

const int stepDelayMs = 50;                    // ~5% of MG996R full speed
const unsigned long REAR_HEADSTART_MS = 3000;  // rear legs lead by 3 s
const int SNAP_STAGGER_MS = 150;               // pause between servos when snapping

bool servosAttached = false;
bool isStanding = false;
bool poseKnown = false;

// Frame protocol: <X>. Only a complete frame triggers an action,
// so electrical noise can't make the robot move.
const char FRAME_START = '<';
const char FRAME_END   = '>';
const int  MAX_FRAME   = 4;
char frameBuf[MAX_FRAME + 1];
int  frameLen = 0;
bool inFrame  = false;

// ---------- battery / telemetry ----------
// NEVER connect the battery directly to A8 if it is above 5 V.
// Use a voltage divider: battery+ --R_TOP-- A8 --R_BOTTOM-- GND (common GND with the Mega).
const int   BATTERY_PIN   = A8;
const float R_TOP         = 10000.0;  // CHECK: resistor from battery+ to A8 (ohms)
const float R_BOTTOM      = 10000.0;  // CHECK: resistor from A8 to GND (ohms)
const int   BATTERY_CELLS = 2;        // CHECK: number of LiPo cells in series (2S = 7.4 V nominal)
const float ADC_REF_VOLTS = 5.0;      // The Mega's reference voltage. Measure the 5V pin and adjust for better accuracy.

const unsigned long SAMPLE_INTERVAL_MS = 100;   // one reading every 100 ms
const unsigned long REPORT_INTERVAL_MS = 3000;  // send to the app every 3 seconds
const int SAMPLE_COUNT = 9;                     // median of the last 9 readings

// LiPo cell (resting voltage) -> percent, in steps of 10 %: 0 %, 10 %, ..., 100 %
const float CELL_VOLTS[11] = {3.30, 3.68, 3.74, 3.77, 3.79, 3.82, 3.87, 3.92, 3.98, 4.06, 4.20};

int samples[SAMPLE_COUNT];
int sampleIndex = 0;
int sampleFill  = 0;
unsigned long lastSampleMs = 0;
unsigned long lastReportMs = 0;
const char* activity = "SITTING";

void sendFrame(const char* text) {
  Serial1.print(FRAME_START);
  Serial1.print(text);
  Serial1.print(FRAME_END);
}

int medianRaw() {
  int sorted[SAMPLE_COUNT];
  for (int i = 0; i < sampleFill; i++) sorted[i] = samples[i];
  for (int i = 1; i < sampleFill; i++) {          // insertion sort, only 9 values
    int v = sorted[i], j = i - 1;
    while (j >= 0 && sorted[j] > v) { sorted[j + 1] = sorted[j]; j--; }
    sorted[j + 1] = v;
  }
  return sorted[sampleFill / 2];
}

float batteryVolts() {
  float pinVolts = medianRaw() * ADC_REF_VOLTS / 1023.0;
  return pinVolts * (R_TOP + R_BOTTOM) / R_BOTTOM;
}

int batteryPercent(float volts) {
  float cell = volts / BATTERY_CELLS;
  if (cell <= CELL_VOLTS[0])  return 0;
  if (cell >= CELL_VOLTS[10]) return 100;
  for (int i = 0; i < 10; i++) {
    if (cell < CELL_VOLTS[i + 1]) {
      float t = (cell - CELL_VOLTS[i]) / (CELL_VOLTS[i + 1] - CELL_VOLTS[i]);
      return (int)(i * 10 + t * 10 + 0.5);
    }
  }
  return 100;
}

void sendActivity() {
  char buf[20];
  snprintf(buf, sizeof(buf), "A:%s", activity);
  sendFrame(buf);
}

void sendTelemetry() {
  if (sampleFill > 0) {
    float volts = batteryVolts();
    int pct = batteryPercent(volts);
    char buf[8];
    snprintf(buf, sizeof(buf), "B:%d", pct);
    sendFrame(buf);
    Serial.print("Battery: "); Serial.print(volts, 2); Serial.print(" V = ");
    Serial.print(pct); Serial.println(" %");
  }
  sendActivity();
}

void setActivity(const char* a) {
  activity = a;
  sendActivity();   // right away, so the app doesn't wait up to 3 s
}

// Called all the time, also in the middle of movements, so readings and reports never stop.
void serviceTelemetry() {
  unsigned long now = millis();
  if (now - lastSampleMs >= SAMPLE_INTERVAL_MS) {
    lastSampleMs = now;
    samples[sampleIndex] = analogRead(BATTERY_PIN);
    sampleIndex = (sampleIndex + 1) % SAMPLE_COUNT;
    if (sampleFill < SAMPLE_COUNT) sampleFill++;
  }
  if (now - lastReportMs >= REPORT_INTERVAL_MS) {
    lastReportMs = now;
    sendTelemetry();
  }
}

// Replaces delay(): waits, but keeps measuring and sending telemetry.
void waitMs(unsigned long ms) {
  unsigned long start = millis();
  while (millis() - start < ms) serviceTelemetry();
}

// ---------- helpers ----------
void attachAll() {
  if (servosAttached) return;
  for (int i = 0; i < 12; i++) servos[i].attach(servoPins[i]);
  servosAttached = true;
}

void flushBluetooth() {
  while (Serial1.available() > 0) Serial1.read();
  inFrame = false;
  frameLen = 0;
}

bool stepGroupOnce(const int* group, int groupSize) {
  bool allDone = true;
  for (int i = 0; i < groupSize; i++) {
    int idx = group[i];
    int target = activeTargets[idx];
    if (currentAngles[idx] < target) {
      currentAngles[idx]++;
      servos[idx].write(currentAngles[idx]);
      allDone = false;
    } else if (currentAngles[idx] > target) {
      currentAngles[idx]--;
      servos[idx].write(currentAngles[idx]);
      allDone = false;
    }
  }
  return allDone;
}

void moveJointStaggered(const int lead[2], const int follow[2],
                        const int targets[12], const char* jointName,
                        unsigned long headstartMs) {
  Serial.print("=== "); Serial.print(jointName); Serial.println(" ===");
  for (int i = 0; i < 2; i++) {
    activeTargets[lead[i]]   = targets[lead[i]];
    activeTargets[follow[i]] = targets[follow[i]];
  }
  // Phase A: the lead pair moves alone
  unsigned long start = millis();
  while (millis() - start < headstartMs) {
    bool leadDone = stepGroupOnce(lead, 2);
    waitMs(stepDelayMs);
    if (leadDone) break;
  }
  // Phase B: the follow pair joins, both move to the target
  bool allDone = false;
  while (!allDone) {
    bool a = stepGroupOnce(lead, 2);
    bool b = stepGroupOnce(follow, 2);
    allDone = a && b;
    waitMs(stepDelayMs);
  }
  waitMs(500);
}

// Attaches one servo at a time to spread out the inrush current.
void snapToPose(const int pose[12]) {
  for (int i = 0; i < 12; i++) {
    if (!servosAttached) servos[i].attach(servoPins[i]);
    servos[i].write(pose[i]);
    currentAngles[i] = pose[i];
    activeTargets[i] = pose[i];
    waitMs(SNAP_STAGGER_MS);
  }
  servosAttached = true;
  poseKnown = true;
}

// ---------- behaviors ----------
void standUp() {
  Serial.println(">> STAND UP");
  setActivity("STANDING_UP");
  if (!poseKnown || !isStanding) {
    snapToPose(layAngles);
    waitMs(1500);
  }
  // Rise: top -> middle -> bottom. Rear legs lead the front legs by 3 s so it doesn't tip backwards.
  moveJointStaggered(topRear,    topFront,    standAngles, "TOP",    REAR_HEADSTART_MS);
  moveJointStaggered(middleRear, middleFront, standAngles, "MIDDLE", REAR_HEADSTART_MS);
  moveJointStaggered(bottomRear, bottomFront, standAngles, "BOTTOM", REAR_HEADSTART_MS);
  isStanding = true;
  setActivity("STANDING");
  Serial.println(">> STAND complete");
}

void sitDown() {
  Serial.println(">> SIT / LAY DOWN");
  if (!poseKnown) {
    snapToPose(layAngles);
    isStanding = false;
    setActivity("SITTING");
    Serial.println(">> SIT (snapped, pose was unknown)");
    return;
  }
  setActivity("SITTING_DOWN");
  attachAll();
  // Reverse order: bottom -> middle -> top. Front legs lead, so the rear is lowered last.
  moveJointStaggered(bottomFront, bottomRear, layAngles, "BOTTOM", REAR_HEADSTART_MS);
  moveJointStaggered(middleFront, middleRear, layAngles, "MIDDLE", REAR_HEADSTART_MS);
  moveJointStaggered(topFront,    topRear,    layAngles, "TOP",    REAR_HEADSTART_MS);
  isStanding = false;
  setActivity("SITTING");
  Serial.println(">> SIT complete");
}

// ---------- command handling ----------
void handleCommand(char cmd) {
  Serial.print("Command: '"); Serial.print(cmd); Serial.println("'");
  switch (cmd) {
    case 'S': case 's': standUp(); break;
    case 'D': case 'd': sitDown(); break;
    default:
      Serial.print("Unknown command char: 0x");
      Serial.println((byte)cmd, HEX);
  }
}

void readBluetooth() {
  while (Serial1.available() > 0) {
    char c = Serial1.read();
    if (c == FRAME_START) { inFrame = true; frameLen = 0; continue; }
    if (!inFrame) {
      Serial.print("Stray byte ignored: 0x"); Serial.println((byte)c, HEX);
      continue;
    }
    if (c == FRAME_END) {
      inFrame = false;
      if (frameLen == 1) handleCommand(frameBuf[0]);
      else { Serial.print("Bad frame, length "); Serial.println(frameLen); }
      frameLen = 0;
      continue;
    }
    if (frameLen < MAX_FRAME) frameBuf[frameLen++] = c;
    else { inFrame = false; frameLen = 0; Serial.println("Frame overflow, discarded"); }
  }
}

// ---------- setup / loop ----------
void setup() {
  Serial.begin(9600);    // USB debug
  Serial1.begin(9600);   // HC-06 on pin 18 (TX1) / pin 19 (RX1)

  Serial.println("=== Heracles v1 (stand/sit via app) ===");
  Serial.println("Frame format: <S> = stand, <D> = sit");
  Serial.println("Telemetry:    <B:pct> battery, <A:state> activity, every 3 s");

  // Throw away whatever the HC-06 sent during startup.
  waitMs(500);
  flushBluetooth();

  // Start in the sit / lie pose and hold it.
  Serial.println("Boot: holding sit pose...");
  snapToPose(layAngles);
  isStanding = false;
  setActivity("SITTING");

  flushBluetooth();
  Serial.println("Ready. Waiting for commands from the app...");
}

void loop() {
  readBluetooth();
  serviceTelemetry();
}
