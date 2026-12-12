# Facebook Messenger Automation Service 🤖

خدمة أوتوماشن متقدمة لإرسال رسائل Facebook Messenger باستخدام Playwright + .NET 8

## 📋 المكونات

- **FbMessenger.Api**: Web API بيستقبل الطلبات
- **FbMessenger.Automation**: محرك Playwright للتحكم بالمتصفح

## 🚀 التثبيت والإعداد

### 1. تثبيت Playwright Browsers

```bash
cd src/FbMessenger.Automation
dotnet build
pwsh bin/Debug/net8.0/playwright.ps1 install chromium
```

إذا لم يكن عندك PowerShell على Linux، استخدم:
```bash
# على Ubuntu/Debian
sudo apt install powershell

# أو استخدم دوت نت مباشرة
dotnet exec ~/.nuget/packages/microsoft.playwright/1.66.0/lib/net8.0/playwright.ps1 install chromium
```

### 2. تسجيل الدخول اليدوي (مرة واحدة فقط)

الـ service يحتاج تسجيل دخول يدوي لأول مرة:

```bash
cd src/FbMessenger.Api
dotnet run
```

عند أول طلب، هيفتح متصفح ويطلب منك تسجيل الدخول يدوياً. الـ session هيتحفظ في `state/facebook-auth.json`.

⚠️ **مهم جداً**: الملف `state/` بيحتوي على cookies حساسة. لا ترفعه على Git أبداً!

## 🎯 الاستخدام

### تشغيل الـ API

```bash
cd src/FbMessenger.Api
dotnet run
```

الـ API هيشتغل على: `http://localhost:5000`  
Swagger UI: `http://localhost:5000/swagger`

### إرسال رسالة

```bash
curl -X POST http://localhost:5000/api/messages/send \
  -H "Content-Type: application/json" \
  -d '{
    "pageId": "123456789",
    "recipientId": "987654321",
    "message": "مرحباً! 👋",
    "timeoutSeconds": 60
  }'
```

**Response:**
```json
{
  "success": true,
  "errorMessage": null,
  "messageId": null,
  "sentAt": "2026-12-12T14:30:00Z"
}
```

### Health Check

```bash
curl http://localhost:5000/api/messages/health
```

## 📁 هيكل المشروع

```
FbMessengerService/
├── src/
│   ├── FbMessenger.Api/              # Web API
│   │   ├── Controllers/
│   │   │   └── MessagesController.cs
│   │   ├── Models/
│   │   │   ├── SendMessageRequest.cs
│   │   │   └── SendMessageResponse.cs
│   │   ├── Services/
│   │   │   └── PlaywrightMessageService.cs
│   │   └── Program.cs
│   │
│   └── FbMessenger.Automation/       # Playwright Engine
│       ├── FacebookAutomation.cs
│       ├── SessionManager.cs
│       └── Program.cs
│
├── state/                            # Session storage (Git ignored)
│   └── facebook-auth.json
├── logs/                             # API logs
└── README.md
```

## ⚠️ تحديات ومحاذير

### 1. Anti-Bot Detection
فيسبوك عنده نظام قوي لاكتشاف البوتات. الحلول:
- استخدام `Headless = false` (متصفح ظاهر)
- إضافة `SlowMo` delays
- User-Agent حقيقي
- عدم إرسال رسائل spam

### 2. Selectors المتغيرة
فيسبوك بيغيّر الـ HTML بشكل دوري. الكود بيستخدم multiple fallback selectors.

### 3. 2FA / Checkpoints
لو فيسبوك طلب تأكيد أمان، الـ session manager هيوقف ويطلب تدخل يدوي.

### 4. Session Expiry
الـ cookies بتنتهي بعد فترة. لو حصل logout، احذف `state/facebook-auth.json` وسجل دخول تاني.

### 5. Rate Limiting
متبعتش رسائل بسرعة كبيرة عشان ما يتبانش. استخدم delays 3-10 ثواني بين الرسائل.

## 🔧 Troubleshooting

### المتصفح مابيفتحش
```bash
# تأكد إن Chromium مثبت
pwsh bin/Debug/net8.0/playwright.ps1 install chromium --force
```

### Session مابيتحفظش
تأكد إن الـ permissions صحيحة على مجلد `state/`:
```bash
mkdir -p state
chmod 755 state
```

### Selectors مش شغالة
الكود فيه multiple selectors للدعم العربي والإنجليزي. لو مازال مش شغال:
1. افتح screenshot من `state/error-*.png`
2. افحص الـ HTML في DevTools
3. حدّث الـ selectors في `FacebookAutomation.cs`

## 🌟 الأفضلية: Facebook Graph API

لو عندك **Page Access Token** و **PSID** (Page-Scoped ID) للمستخدمين، استخدم الـ **Official Messenger Platform API**:

```bash
curl -X POST "https://graph.facebook.com/v19.0/me/messages?access_token=YOUR_TOKEN" \
  -H "Content-Type: application/json" \
  -d '{
    "recipient": {"id": "PSID"},
    "message": {"text": "Hello"}
  }'
```

**مميزات Graph API:**
- ✅ رسمي ومستقر 100%
- ✅ أسرع 100x من Playwright
- ✅ مفيش خطر ban
- ✅ Scale بشكل لا محدود

**متى تستخدم Playwright:**
- ❌ مفيش Page Access Token
- ❌ بتبعت من personal account مش page
- ❌ ما عندكش PSID (عندك username فقط)

## 📝 Logs

الـ logs بتتحفظ في:
- Console output (realtime)
- `logs/api-YYYYMMDD.log` (يومي)

## 🛡️ الأمان

- لا تشارك `state/facebook-auth.json` مع أحد
- لا ترفع الملف على Git
- استخدم HTTPS في Production
- أضف Authentication للـ API
- استخدم Rate Limiting

## 📦 Production Deployment

للاستخدام في Production، يُنصح بـ:

1. **Queue System**: استخدم RabbitMQ أو Redis Queue
2. **Background Worker**: شغّل browser session واحد persistent
3. **Multiple Workers**: لو عندك أكثر من page
4. **Health Checks**: مراقبة دورية للـ session
5. **Retry Logic**: إعادة محاولة عند الفشل
6. **Monitoring**: Serilog + Seq أو ELK Stack

## 🤝 Contributing

Pull requests مرحب بيها! خصوصاً لـ:
- تحسين selectors
- دعم لغات إضافية
- Error handling أفضل
- Production-ready features

## 📄 License

MIT License - استخدمها كما تشاء

## ⚡ Next Steps

- [ ] إضافة Queue System (Channels/RabbitMQ)
- [ ] Background Worker Service
- [ ] Health monitoring endpoint
- [ ] Retry with exponential backoff
- [ ] Support للصور والملفات
- [ ] Multi-account support
- [ ] Admin dashboard

---

**Made with ❤️ using .NET 8 + Playwright**
