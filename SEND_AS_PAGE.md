# 📄 إرسال رسائل Messenger باسم صفحة Facebook

إرسال رسائل Messenger **باسم الصفحة** بدلاً من الحساب الشخصي.

---

## ✅ إيه اللي اتغير

- الـ browser بيشتغل **headless** (من غير نافذة) بعد أول مرة.
- الـ login بيحصل **مرة واحدة بس**: أول مرة بيفتح نافذة عشان تسجل دخول، والـ session بيتحفظ في بروفايل Chromium.
- السويتش للصفحة **تلقائي** وبيتأكد منه. لو فشل، الطلب بيرجع error، ومش بيبعت من حسابك الشخصي.
- البروفايل بيحفظ كل حاجة (cookies + IndexedDB)، فالمحادثات المشفرة (E2EE) بتشتغل.

---

## 🚀 الاستخدام

```bash
curl -X POST http://localhost:5117/api/Messages/send \
  -H 'Content-Type: application/json' \
  -d '{
  "pageId": "61597051743674",
  "recipientId": "100006012242994",
  "message": "hello",
  "timeoutSeconds": 60
}'
```

**الرد:** `202` فيه `jobId`، لأن الإرسال بقى بيتعمل في الخلفية (الـ pacing ممكن ياخد دقايق). تابع النتيجة بـ:

```bash
curl http://localhost:5117/api/Messages/jobs/<jobId>
# status: Queued | Sending | Sent | Failed
```

> للتشغيل على Railway أو Docker (من غير شاشة، والـ login عن طريق الـ API) شوف `DEPLOY_RAILWAY.md`.

**اللي بيحصل:**

1. **أول مرة بس:** نافذة Chrome بتفتح على صفحة الـ login. سجّل دخول بحسابك الشخصي (اللي هو Admin أو Editor على الصفحة) واستنى. عندك `LoginTimeoutSeconds` (الافتراضي 180 ثانية).
2. **المرات الجاية:** الـ browser بيفتح headless، ويتأكد إن الـ session لسه شغال.
3. لو الـ session مش على الصفحة، بيروح على `profile.php?id=<pageId>` ويضغط **"Switch Now"** أو **"التبديل الآن"**.
4. بيتأكد إن الصفحة بقت الـ acting identity (cookie `i_user` = ID الصفحة). لو لأ، بيرجع error.
5. بيفتح المحادثة مع `recipientId` ويبعت الرسالة.

---

## ⚙️ الإعدادات

في `src/FbMessenger.Api/appsettings.json`:

```json
"Facebook": {
  "Headless": true,
  "UserDataDir": "state/chrome-profile",
  "LoginTimeoutSeconds": 180,
  "Pacing": {
    "ActionDelayMinMs": 1000,
    "ActionDelayMaxMs": 4000,
    "KeyDelayMinMs": 60,
    "KeyDelayMaxMs": 180,
    "GapMinSec": 60,
    "GapMaxSec": 180,
    "MaxSendsPerDay": 30
  }
}
```

- **`Headless`**: حط `false` لو عايز تشوف الـ browser وهو شغال (للتصحيح).
- **`UserDataDir`**: مكان البروفايل اللي فيه الـ login. المسار نسبي للمكان اللي بتشغّل منه `dotnet run`، فشغّل الـ API من `src/FbMessenger.Api`.
- **`Pacing`**: تأخيرات عشوائية بين الخطوات (الكتابة حرف حرف، والوقفات قبل الضغط)، وفاصل عشوائي بين كل رسالة والتانية، وحد أقصى لعدد الرسايل في اليوم. الـ counter بيتحفظ في `state/send-quota.json` فالـ restart ما بيصفرهوش. `MaxSendsPerDay: 0` يعني مفيش حد.
- **`timeoutSeconds`** في الـ request بيتقفل بين 10 و120 ثانية، وده حد أقصى لتحميل الصفحات بس، مش بيأثر على سرعة الإرسال.

---

## 🔍 Logs متوقعة

**المرة الأولى (login):**
```
⚠️ No valid Facebook session in .../state/chrome-profile. Opening a visible window for a one-time login...
✅ Login detected. Session saved to .../state/chrome-profile
```

**المرات الجاية:**
```
✅ Saved Facebook session is valid
Switching to page 61597051743674...
✅ Now acting as page 61597051743674
Opening conversation: https://www.facebook.com/messages/t/100006012242994
✅ Message sent successfully!
```

**لو الصفحة already active:**
```
Already acting as page 61597051743674
```

---

## ⚠️ ملاحظات مهمة

### 1. الحساب لازم يكون Admin أو Editor
لو الحساب مش Admin على الصفحة، مفيش زر Switch، والطلب هيرجع:
`No 'Switch' control found for page ...`

### 2. تغيير الحساب
امسح البروفايل وسجّل دخول من جديد:
```bash
rm -rf state/chrome-profile
```

### 3. ملف الـ session القديم
`state/facebook-auth.json` مش بيتستخدم خلاص. تقدر تمسحه.

### 4. ⚠️ سياسة Facebook
أتمتة حساب شخصي عن طريق الـ browser مخالفة لشروط Facebook، وممكن الحساب يتقيد أو يتقفل. الطريقة الرسمية هي **Messenger Platform** (Graph API بـ Page access token)، وهي بتسمح بالرد على الناس اللي كلموا الصفحة في آخر 24 ساعة.

---

## 🐛 Troubleshooting

### "Facebook login was not completed"
سجّل دخول في النافذة اللي اتفتحت، وكمّل أي تحقق إضافي (2FA / checkpoint). عندك `LoginTimeoutSeconds` عشان تكمّل.

### "No 'Switch' control found for page ..."
- الحساب مش Admin على الصفحة. الحل: أضفه كـ Admin أو Editor.
- أو Facebook غيّر شكل الزر. ابعت الـ screenshot من `state/error-*.png`.

### "Clicked Switch, but the session is not acting as page ..."
الزر اتضغط بس الـ `i_user` cookie ما اتغيّرش لـ ID الصفحة. ابعت الـ log وآخر screenshot من `state/error-*.png`.

### "Daily send limit reached"
وصلت للحد اليومي في `Pacing:MaxSendsPerDay`. الحد بيتصفر بكرة. ولو عايز تغيّره، عدّل الـ setting.

### "Waiting Ns before the next send"
ده طبيعي: الـ API مستني الفاصل العشوائي بين الرسايل قبل ما يفتح الـ browser. الـ request بيتأخر لحد ما يخلص الانتظار.

### "Could not find the message box for this conversation"
- الـ `recipientId` لازم يكون ID محادثة موجودة.
- جرّب بـ `Headless: false` وشوف الصفحة بتعمل إيه.

---

## 🎯 الخلاصة

| الحالة | اللي بيحصل |
|--------|-----------|
| أول تشغيل | نافذة تفتح، تسجل دخول مرة واحدة |
| تشغيل عادي | headless، وبيعمل switch تلقائي للصفحة |
| الصفحة active بالفعل | بيبعت مباشرة |
| switch فشل | error واضح، **مش** بيبعت من الحساب الشخصي |
