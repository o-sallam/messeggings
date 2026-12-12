# 🚀 Setup Guide - Facebook Messenger Automation

دليل سريع لتشغيل المشروع من الصفر.

## ✅ المتطلبات

- **.NET 8 SDK أو أحدث** (لديك .NET 10 ✓)
- **Node.js** (لتثبيت Playwright browsers)
- حساب فيسبوك نشط

## 📦 خطوات التثبيت

### 1. Clone/Download المشروع

```bash
cd /home/osallam/public/messeggings
```

### 2. Restore Dependencies

```bash
dotnet restore
```

### 3. Build المشروع

```bash
dotnet build
```

### 4. تثبيت Chromium Browser

```bash
./install-browsers.sh
```

أو يدوياً:
```bash
node ~/.nuget/packages/microsoft.playwright/1.66.0/.playwright/package/cli.js install chromium
```

### 5. تشغيل الـ API

```bash
cd src/FbMessenger.Api
dotnet run
```

الـ API هيشتغل على: **http://localhost:5000**

## 🔐 تسجيل الدخول (أول مرة فقط)

عند أول request، المتصفح هيفتح تلقائياً وهيطلب منك:

1. ✍️ **تسجيل الدخول يدوياً** على فيسبوك
2. ✅ إكمال أي تحقق (2FA، إن وُجد)
3. ⏳ انتظر حتى يتم حفظ الـ session في `state/facebook-auth.json`

بعد كده، كل الطلبات هتستخدم نفس الـ session تلقائياً.

## 🧪 اختبار الـ API

### عبر Swagger UI

افتح المتصفح: **http://localhost:5000/swagger**

### عبر curl

```bash
curl -X POST http://localhost:5000/api/messages/send \
  -H "Content-Type: application/json" \
  -d '{
    "pageId": "optional_page_id",
    "recipientId": "100012345678901",
    "message": "السلام عليكم! 👋 هذه رسالة اختبارية.",
    "timeoutSeconds": 60
  }'
```

**ملاحظة مهمة:** `recipientId` لازم يكون الـ **Facebook User ID** للشخص (رقم طويل)، مش الـ username.

### الحصول على Facebook User ID

**الطريقة الأسهل:**
1. افتح profile الشخص على فيسبوك
2. اضغط على URL وشوف الرقم
3. أو استخدم موقع: https://findmyfbid.com/

**من المحادثة:**
1. افتح Messenger.com
2. اختار المحادثة
3. شوف الـ URL: `https://www.facebook.com/messages/t/100012345678901`
4. الرقم بعد `/t/` هو الـ ID

## 📂 هيكل الملفات المهمة

```
/home/osallam/public/messeggings/
├── src/
│   ├── FbMessenger.Api/          # REST API
│   │   ├── Controllers/
│   │   │   └── MessagesController.cs
│   │   ├── Program.cs
│   │   └── appsettings.json
│   │
│   └── FbMessenger.Automation/   # Playwright Logic
│       ├── FacebookAutomation.cs
│       └── SessionManager.cs
│
├── state/                        # ⚠️ حساس - مش للـ Git
│   └── facebook-auth.json        # Session cookies
│
├── logs/                         # API logs
│   └── api-20261212.log
│
├── install-browsers.sh           # تثبيت Chromium
└── README.md
```

## 🔧 Troubleshooting

### مشكلة: `Chromium not found`

```bash
# إعادة تثبيت
./install-browsers.sh
```

### مشكلة: `Session expired`

```bash
# امسح الـ session واعمل login جديد
rm -f state/facebook-auth.json
```

### مشكلة: `Message box not found`

الـ selectors ممكن تتغير مع updates فيسبوك. افتح screenshot في `state/error-*.png` وافحص الـ HTML.

### مشكلة: `Timeout waiting for login`

عندك 3 دقايق للـ login. لو محتاج وقت أكتر، عدّل الـ timeout في `SessionManager.cs`:

```csharp
await page.WaitForURLAsync(url => !url.Contains("/login"), 
    new() { Timeout = 300_000 }); // 5 دقايق
```

## 📊 Logs

الـ logs بتظهر في:
1. **Console** (realtime)
2. **logs/api-YYYYMMDD.log** (يومي)

عشان تشوف الـ logs الحية:

```bash
tail -f logs/api-*.log
```

## 🛡️ ملاحظات أمنية

1. ⚠️ **مفيش مشاركة للـ `state/` folder** - فيه cookies حساسة
2. 🔒 ضيف authentication للـ API قبل Production
3. 📊 استخدم rate limiting عشان ما تخالفش Facebook policies
4. 🚫 ممنوع إرسال spam - ممكن يؤدي لـ ban

## ⚡ Next Steps

بعد ما تتأكد إن كل حاجة شغالة:

1. اقرأ [README.md](README.md) للتفاصيل الكاملة
2. اضبط الـ logging levels في `appsettings.json`
3. فكّر في استخدام **Queue System** للـ production
4. اقرأ عن **Facebook Messenger Platform API** كبديل رسمي

## 📞 Need Help?

- 📖 [README.md](README.md) - الدليل الكامل
- 🐛 Issues? افحص `state/error-*.png` screenshots
- 📝 Logs في `logs/` folder

---

**Happy Automating! 🚀**
