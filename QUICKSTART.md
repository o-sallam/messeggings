# ⚡ Quick Start - جاهز للتشغيل في 3 خطوات!

## ✅ المشروع جاهز تماماً

كل شيء مثبت ومُعد مسبقاً:
- ✅ .NET Projects (API + Automation)
- ✅ All NuGet Packages
- ✅ Chromium Browser
- ✅ Project Structure

## 🚀 ابدأ الآن!

### 1️⃣ شغّل الـ API

```bash
cd src/FbMessenger.Api
dotnet run
```

الـ API هيشتغل على: **http://localhost:5000**

### 2️⃣ افتح Swagger UI

في المتصفح، روح على:
```
http://localhost:5000/swagger
```

### 3️⃣ جرّب إرسال رسالة

#### عبر Swagger UI:
1. اضغط على `POST /api/messages/send`
2. اضغط "Try it out"
3. املأ البيانات:
```json
{
  "recipientId": "100012345678901",
  "message": "مرحباً! 👋",
  "timeoutSeconds": 60
}
```
4. اضغط "Execute"

#### أو عبر curl:

```bash
curl -X POST http://localhost:5000/api/messages/send \
  -H "Content-Type: application/json" \
  -d '{
    "recipientId": "100012345678901",
    "message": "السلام عليكم! 👋",
    "timeoutSeconds": 60
  }'
```

## 🔐 أول رسالة - تسجيل الدخول

عند أول طلب:
1. 🌐 المتصفح هيفتح تلقائياً
2. ✍️ **سجّل دخول يدوياً** على فيسبوك
3. ✅ أكمل أي تحقق (2FA)
4. ⏳ انتظر... الـ session هيتحفظ تلقائياً
5. 🎉 كل الطلبات بعد كده تلقائية!

## 📋 الحصول على Recipient ID

**من المحادثة:**
1. افتح messenger.com
2. افتح محادثة الشخص
3. شوف الـ URL: `https://www.facebook.com/messages/t/100012345678901`
4. الرقم الطويل بعد `/t/` هو الـ ID

**أو استخدم:**
- https://findmyfbid.com/

## 📊 متابعة الـ Logs

```bash
# في terminal تاني
cd /home/osallam/public/messeggings
tail -f logs/api-*.log
```

## 🧪 Test Script

```bash
# Health check
curl http://localhost:5000/api/messages/health

# Send test message
./examples/test-api.sh 100012345678901 "رسالة تجريبية"
```

## 📂 الملفات المهمة

| الملف | الوصف |
|------|-------|
| `src/FbMessenger.Api/` | REST API Server |
| `src/FbMessenger.Automation/` | Playwright Logic |
| `state/facebook-auth.json` | Session (بعد أول login) |
| `logs/` | API logs |
| `examples/` | Test scripts & HTTP files |

## 🛠️ Commands سريعة

```bash
# Build
dotnet build

# Run API
cd src/FbMessenger.Api && dotnet run

# Clean logs
rm -f logs/*.log

# Reset session (logout)
rm -f state/facebook-auth.json

# View logs
tail -f logs/api-*.log
```

## ⚠️ Troubleshooting

| المشكلة | الحل |
|---------|------|
| Session expired | `rm -f state/facebook-auth.json` |
| Chromium not found | `./install-browsers.sh` |
| Port 5000 in use | عدّل في `appsettings.json` |
| Login timeout | عندك 3 دقايق - لو محتاج أكتر، عدّل `SessionManager.cs` |

## 📖 المزيد من التفاصيل

- [README.md](README.md) - الدليل الكامل
- [SETUP.md](SETUP.md) - شرح التثبيت بالتفصيل
- [examples/](examples/) - أمثلة وتطبيقات

## ⚡ مستعد للـ Production?

اقرأ عن:
1. **Queue System** (RabbitMQ/Redis)
2. **Background Workers**
3. **Rate Limiting**
4. **Authentication & Authorization**
5. **Facebook Graph API** (البديل الرسمي الأفضل)

---

**🎉 كل شيء جاهز - استمتع بالاستخدام!**
