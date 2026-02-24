import paho.mqtt.client as mqtt
import json
import time
import random

MQTT_BROKER = "broker.hivemq.com"

client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2)

try:
    client.connect(MQTT_BROKER, 1883)
    print(f"🚀 PLC Simülatörü {MQTT_BROKER} adresine bağlandı.")
except Exception as e:
    print(f"Bağlantı hatası: {e}")

while True:
    payload = {
        "DeviceId": "AA-BB-CC-DD-00-00",
        "RPM": random.randint(500, 1500)    ,
        "HealthScore": random.randint(30, 100),
        "XAxisAccelerationRMS": random.uniform(0.1, 0.5),
        "YAxisAccelerationRMS": random.uniform(0.1, 0.5),
        "ZAxisAccelerationRMS": random.uniform(0.1, 0.5),
        "MaxAccelerationRMS": random.uniform(0.5, 0.8),
        "XAxisVelocityRMS": random.uniform(1.0, 2.0),
        "YAxisVelocityRMS": random.uniform(1.0, 2.0),
        "ZAxisVelocityRMS": random.uniform(1.0, 2.0),
        "MaxVelocityRMS": random.uniform(2.0, 3.0),
        "MaxCrestFactor": random.uniform(3.0, 5.0),
        "Temperature": random.uniform(40, 60)
    }
    # Veriyi gönder
    result = client.publish("factory/telemetry", json.dumps(payload))
    if result.rc == 0:
        print(f"📤 Gönderilen veri: {payload}")
    else:
        print("❌ Veri gönderilemedi!")
    
    time.sleep(2)