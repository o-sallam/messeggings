# 🧪 Testing Guide - Facebook Messenger API

دليل الاختبار الشامل من smoke test لحد production testing.

---

## ⚡ Quick Smoke Test

### 1. شغّل الـ API (في terminal منفصل):
```bash
cd src/FbMessenger.Api
dotnet run
```

### 2. شغّل الـ Smoke Test:
```bash
./smoke-test.sh
```

**المتوقع:**
- ✅ كل الـ tests تعدي
- ✅ API بيرد على الطلبات
- ⚠️ Session warning (طبيعي لأول مرة)

---

## 🔐 اختبار Session Setup (أول مرة)

### الطريقة 1: عبر API request

```bash
curl -X POST http://localhost:5000/api/messages/send \
  -H "Content-Type: application/json" \
  -d '{
    "recipientId": "any-test-id",
    "message": "test",
    "timeoutSeconds": 180
  }'
```

**ما هيحصل:**
1. 🌐 Chromium هيفتح تلقائياً
2. 📄 هينقلك على facebook.com/login
3. ✍️ سجل دخول يدوياً
4. ⏳ انتظر... (عندك 3 دقايق)
5. ✅ Session هيتحفظ في `state/facebook-auth.json`

### الطريقة 2: عبر Automation project مباشرة

```bash
cd src/FbMessenger.Automation
dotnet run
```

---

## 📊 مستويات الاختبار

### **Level 1: Unit Tests** (محليّة - بدون Facebook)

#### Test 1: Health Endpoint
```bash
curl http://localhost:5000/api/messages/health
```

**Expected:**
```json
{
  "status": "healthy",
  "timestamp": "2026-12-12T14:30:00Z"
}
```

#### Test 2: Validation
```bash
# Test missing recipientId
curl -X POST http://localhost:5000/api/messages/send \
  -H "Content-Type: application/json" \
  -d '{"message": "test"}'
```

**Expected:** `HTTP 400 Bad Request`

#### Test 3: Empty message
```bash
curl -X POST http://localhost:5000/api/messages/send \
  -H "Content-Type: application/json" \
  -d '{"recipientId": "123", "message": ""}'
```

**Expected:** `HTTP 400 Bad Request`

---

### **Level 2: Integration Tests** (مع Browser بدون Facebook)

#### Test Session Manager
```bash
cd src/FbMessenger.Automation
# Edit Program.cs to add test code if needed
dotnet run
```

**Check:**
- ✅ Browser opens
- ✅ Navigates to facebook.com
- ✅ Waits for login

---

### **Level 3: End-to-End Test** (مع Facebook حقيقي)

#### الخطوة 1: تحضير recipient ID

**الطريقة الأسهل:**
1. افتح messenger.com
2. اختار أي محادثة
3. شوف الـ URL: `https://www.facebook.com/messages/t/100012345678901`
4. انسخ الـ ID: `100012345678901`

**أو استخدم:**
- https://findmyfbid.com/
- Developer Tools → Network → XHR requests

#### الخطوة 2: إرسال رسالة تجريبية

```bash
# Replace with real ID
RECIPIENT_ID="100012345678901"

curl -X POST http://localhost:5000/api/messages/send \
  -H "Content-Type: application/json" \
  -d "{
    \"recipientId\": \"${RECIPIENT_ID}\",
    \"message\": \"🧪 Test from API - $(date +%T)\",
    \"timeoutSeconds\": 60
  }"
```

#### الخطوة 3: تحقق من النتيجة

**في Console logs:**
```
[INFO] Sending message to recipient 100012345678901
[INFO] Looking for message input box...
[INFO] Typing message...
[INFO] Sending message...
[INFO] ✅ Message sent successfully!
```

**في Response:**
```json
{
  "success": true,
  "errorMessage": null,
  "sentAt": "2026-12-12T14:35:00Z"
}
```

**في Messenger:**
- ✅ الرسالة ظهرت في المحادثة

---

## 🐛 Troubleshooting Common Issues

### Issue 1: `Session expired`

**الأعراض:**
```json
{
  "success": false,
  "errorMessage": "Could not find message input box"
}
```

**الحل:**
```bash
# Delete session and re-login
rm -f state/facebook-auth.json

# Send new request (will trigger login)
curl -X POST http://localhost:5000/api/messages/send ...
```

---

### Issue 2: `Selector not found`

**الأعراض:**
- Screenshots في `state/error-*.png`
- Log: `Could not find message input box`

**الحل:**
```bash
# Check screenshot
ls -lh state/error-*.png

# Open it to see what's on screen
# If you're on a desktop:
# xdg-open state/error-*.png
```

**الأسباب المحتملة:**
1. Facebook غيّر الـ HTML structure
2. Conversation لم يتم تحميلها بشكل كامل
3. Recipient ID غير صحيح
4. الحساب محظور/مقيّد

---

### Issue 3: `Timeout waiting for login`

**الأعراض:**
```
[ERROR] Login timeout. Please try again.
```

**الحل:**
- عندك 3 دقايق فقط للـ login
- لو محتاج أكثر، عدّل في `SessionManager.cs`:

```csharp
await page.WaitForURLAsync(url => !url.Contains("/login"), 
    new() { Timeout = 300_000 }); // 5 minutes
```

---

### Issue 4: Browser لا يفتح

**Check:**
```bash
# Verify Chromium is installed
ls ~/.cache/ms-playwright/chromium*/chrome

# Reinstall if needed
./install-browsers.sh
```

---

## 📈 Performance Testing

### Test 1: API Response Time (بدون browser)

```bash
time curl -X POST http://localhost:5000/api/messages/health
```

**Expected:** < 100ms

### Test 2: Message Send Time (مع browser)

```bash
time curl -X POST http://localhost:5000/api/messages/send \
  -H "Content-Type: application/json" \
  -d '{
    "recipientId": "REAL_ID",
    "message": "Performance test",
    "timeoutSeconds": 60
  }'
```

**Expected:** 5-15 seconds (أول مرة أبطأ)

### Test 3: Concurrent Requests

```bash
# في terminal منفصل
curl -X POST http://localhost:5000/api/messages/send ... &
curl -X POST http://localhost:5000/api/messages/send ... &
```

**Expected:**
- الطلب الأول يشتغل
- الطلب الثاني ينتظر (SemaphoreSlim)
- ما فيش race condition

---

## 🔒 Security Testing

### Test 1: Input Validation

```bash
# XSS attempt
curl -X POST http://localhost:5000/api/messages/send \
  -H "Content-Type: application/json" \
  -d '{
    "recipientId": "<script>alert(1)</script>",
    "message": "test"
  }'
```

**Expected:** Rejected or sanitized

### Test 2: Large Message

```bash
# Generate 10KB message
LARGE_MSG=$(head -c 10000 < /dev/urandom | base64)

curl -X POST http://localhost:5000/api/messages/send \
  -H "Content-Type: application/json" \
  -d "{
    \"recipientId\": \"123\",
    \"message\": \"$LARGE_MSG\"
  }"
```

**Expected:** May timeout or be rejected by Facebook

---

## 📝 Test Checklist

قبل Production، تأكد من:

### Functionality
- [ ] Health endpoint works
- [ ] Validation rejects invalid input
- [ ] Session persists across requests
- [ ] Browser opens on first request
- [ ] Login workflow completes
- [ ] Message sends successfully
- [ ] Error handling works
- [ ] Screenshots saved on error
- [ ] Logs are detailed and readable

### Performance
- [ ] API responds < 100ms (health)
- [ ] Message sends in < 20s (average)
- [ ] No memory leaks after 100 messages
- [ ] CPU usage reasonable

### Security
- [ ] `state/` folder in .gitignore
- [ ] No secrets in logs
- [ ] Input validation working
- [ ] CORS configured properly
- [ ] Rate limiting (if added)

### Documentation
- [ ] README is complete
- [ ] SETUP guide works
- [ ] Examples are tested
- [ ] API documented (Swagger)

---

## 🎯 Test Scenarios Matrix

| Scenario | Input | Expected Result |
|----------|-------|-----------------|
| Valid message | Real ID + text | ✅ Success |
| Invalid ID | Fake ID | ❌ Error + screenshot |
| Empty message | "" | ❌ 400 Bad Request |
| No recipient | null | ❌ 400 Bad Request |
| Session expired | Old cookie | 🔄 Re-login prompt |
| Long message | 5000 chars | ⚠️ May truncate or fail |
| Emoji message | "👋🎉" | ✅ Success |
| Arabic message | "مرحباً" | ✅ Success |
| Concurrent 2x | 2 requests | ✅ Sequential |
| Timeout test | timeout=5 | ⚠️ May fail |

---

## 📊 Test Reports

### Generate Test Report

```bash
# Run smoke test and save output
./smoke-test.sh | tee test-report-$(date +%Y%m%d-%H%M%S).txt
```

### Check Logs

```bash
# View latest log
tail -f logs/api-*.log

# Search for errors
grep ERROR logs/api-*.log

# Count successful sends
grep "Message sent successfully" logs/api-*.log | wc -l
```

---

## 🚀 Ready for Production?

بعد ما كل الـ tests تعدي:

1. ✅ **Smoke test passes**
2. ✅ **Real message delivered**
3. ✅ **Session persists**
4. ✅ **Error handling works**
5. ✅ **Logs are clean**

**Next:** اقرأ [PRODUCTION.md](PRODUCTION.md) للخطوات التالية.

---

## 💡 Tips

- **Always test with a secondary account first** - حسابك الرئيسي ممكن يتقفل
- **Don't send spam** - فيسبوك بيكتشف البوتات بسرعة
- **Use delays** - 5-10 ثواني بين الرسائل minimum
- **Monitor logs** - أي حاجة غريبة، وقف فوراً
- **Keep session file safe** - هي زي الـ password

---

**Happy Testing! 🧪**
