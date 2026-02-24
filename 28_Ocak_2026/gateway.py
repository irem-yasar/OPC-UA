import json
import paho.mqtt.client as mqtt
from opcua import Server, ua
import time
import psycopg2
import bcrypt

# --- AYARLAR ---
MQTT_BROKER = "broker.hivemq.com"
OPC_ENDPOINT = "opc.tcp://127.0.0.1:4840"
DB_PARAMS = {
    "host": "localhost",
    "database": "WiserSenseDb",
    "user": "postgres",
    "password": "YOUR_PASSWORD"
}

owner_cache = {}

# --- YARDIMCI VERİTABANI FONKSİYONLARI ---
def verify_user(username, password):
    try:
        if isinstance(password, bytes): password = password.decode('utf-8').strip()
        conn = psycopg2.connect(**DB_PARAMS)
        cur = conn.cursor()
        cur.execute('SELECT "PasswordHash" FROM "Users" WHERE "Username" = %s', (username,))
        res = cur.fetchone()
        cur.close(); conn.close()
        if res:
            db_hash = res[0].strip()
            try:
                if bcrypt.checkpw(password.encode('utf-8'), db_hash.encode('utf-8')):
                    return True
            except: pass
            if password == db_hash: return True
        return False
    except: return False

def pre_create_nodes():
    """Veritabanındaki tüm aktif cihazlar için OPC UA düğümlerini önceden oluşturur."""
    print("🔄 Adres alanı yapılandırılıyor...")
    try:
        conn = psycopg2.connect(**DB_PARAMS)
        cur = conn.cursor()
        cur.execute('SELECT "DeviceCode", "AppUserId" FROM "Devices" WHERE "IsActive" = true')
        rows = cur.fetchall()
        
        metrics = ["RPM", "Temperature", "HealthScore", "XAxisAccelerationRMS", 
                   "YAxisAccelerationRMS", "ZAxisAccelerationRMS", "MaxAccelerationRMS",
                   "XAxisVelocityRMS", "YAxisVelocityRMS", "ZAxisVelocityRMS", 
                   "MaxVelocityRMS", "MaxCrestFactor"]

        for device_code, user_id in rows:
            for m in metrics:
                node_path = f"{user_id}/{device_code}/{m}"
                node_id = ua.NodeId(node_path, idx)
                try:
                    server.get_node(node_id)
                except:
                    var = server.nodes.objects.add_variable(node_id, node_path, 0.0, ua.VariantType.Float)
                    var.set_writable()
                    init_val = ua.DataValue(ua.Variant(0.0, ua.VariantType.Float))
                    init_val.StatusCode = ua.StatusCode(ua.StatusCodes.Good)
                    var.set_value(init_val)
            print(f"✅ Cihaz hazırlandı: {device_code}")
            
        cur.close(); conn.close()
    except Exception as e:
        print(f"❌ Ön yükleme hatası: {e}")

def get_allowed_devices(username):
    try:
        conn = psycopg2.connect(**DB_PARAMS)
        cur = conn.cursor()
        query = """
            SELECT d."DeviceCode" FROM "Devices" d 
            JOIN "Users" u ON d."AppUserId" = u."Id" 
            WHERE u."Username" = %s AND d."IsActive" = true
        """
        cur.execute(query, (username,))
        devs = [r[0] for r in cur.fetchall()]
        cur.close(); conn.close()
        return devs
    except: return []

def get_owner_id(device_code):
    if device_code in owner_cache: return owner_cache[device_code]
    try:
        conn = psycopg2.connect(**DB_PARAMS)
        cur = conn.cursor()
        cur.execute('SELECT "AppUserId" FROM "Devices" WHERE "DeviceCode" = %s', (device_code,))
        res = cur.fetchone()
        cur.close(); conn.close()
        if res:
            owner_cache[device_code] = res[0]
            return res[0]
    except: return None

# --- GÜVENLİK YÖNETİCİSİ ---
class Gatekeeper:
    def __init__(self):
        self.session_context = {}

    def get_user(self, isession, username, password, certificate=None):
        """Kullanıcıyı doğrular ve sisteme tanıtır."""
        if username == "admin" and password == "admin_password": # Admin şifreni buraya yaz
            return ua.User(name="admin")
            
        if verify_user(username, password):
            # Kullanıcı geçerliyse veritabanı ID'sini ve cihazlarını önbelleğe al
            allowed_devices = get_allowed_devices(username)
            user_id = self._get_user_id_from_db(username)
            
            # Bu session için yetki bağlamını oluştur
            self.session_context[isession.session_id] = {
                "userId": str(user_id), 
                "devices": allowed_devices
            }
            print(f"✅ Oturum Açıldı: {username} (ID: {user_id})")
            return ua.User(name=username)
            
        return ua.User(name="anonymous")

    def check_user_token(self, isession, id_token):
        # get_user zaten doğrulamayı yaptığı için burada sadece True dönebiliriz
        return True

    def allow_access(self, isession, user, node, access_type):
        node_id_str = str(node.Identifier) if hasattr(node, "Identifier") else str(node)
        
        # Admin her şeye erişir
        if user.name == "admin": 
            return True
            
        # Anonim kullanıcı hiçbir şeye erişemez
        if user.name == "anonymous" or not user.name:
            return False

        try:
            parts = node_id_str.split("/")
            if len(parts) >= 3:
                req_user_id, req_device_mac = parts[0], parts[1]
                context = self.session_context.get(isession.session_id)
                
                if not context: 
                    return False
                
                # BOLA Kontrolü: İstek atılan klasör kullanıcının kendi ID'si mi?
                # Ve cihaz kullanıcının yetki listesinde mi?
                if req_user_id == context["userId"] and req_device_mac in context["devices"]:
                    return True
                    
            return False
        except: 
            return False

# --- SUNUCU KURULUMU ---
server = Server()
server.set_endpoint(OPC_ENDPOINT)
server.set_server_name("WiserSense_Gateway")
server.set_security_IDs(["Username"])
server.iserver.user_manager = Gatekeeper()

original_create_monitored_items = server.iserver.subscription_service.create_monitored_items
def hooked_create_monitored_items(params):
    session = None
    try:
        for s in server.iserver.sessions.values():
            if s.session_id == params.SessionId:
                session = s; break
    except: pass
    if session:
        user = session.user
        for item in params.ItemsToCreate:
            server.iserver.user_manager.allow_access(session, user, item.ItemToCreate.NodeId, "Subscribe")
    return original_create_monitored_items(params)

server.iserver.subscription_service.create_monitored_items = hooked_create_monitored_items
idx = server.register_namespace("http://wisersense.io")

def on_message(client, userdata, msg):
    try:
        data = json.loads(msg.payload.decode())
        device_code = data.get("DeviceId")
        user_id = get_owner_id(device_code)
        if user_id is None: return
        for key, value in data.items():
            if key == "DeviceId" or value is None: continue
            node_path = f"{user_id}/{device_code}/{key}"
            print(f"📥 Güncelleme: {node_path} = {value}")
            node_id = ua.NodeId(node_path, idx)
            try:
                node = server.get_node(node_id)
                node.set_value(ua.DataValue(ua.Variant(float(value), ua.VariantType.Float)))
            except:
                var = server.nodes.objects.add_variable(node_id, node_path, 0.0)
                var.set_writable() 
                var.set_value(ua.DataValue(ua.Variant(0.0, ua.VariantType.Float)))
    except: pass

mqtt_client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2)
mqtt_client.on_message = on_message
mqtt_client.connect(MQTT_BROKER, 1883)
mqtt_client.subscribe("factory/telemetry")
mqtt_client.loop_start()

try:
    pre_create_nodes() 
    server.start()
    while True: time.sleep(1)
except KeyboardInterrupt: pass
finally:
    mqtt_client.loop_stop(); server.stop()