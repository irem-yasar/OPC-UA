import bcrypt

password = "admin".encode('utf-8')

# Salt oluştur (11 tur zorluk)
salt = bcrypt.gensalt(rounds=11)

# Hash oluştur
hashed = bcrypt.hashpw(password, salt)

print(hashed.decode('utf-8'))