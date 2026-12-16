# تجهيز جهاز المطوّر لـ ISTDocAi والكيت

## هتستلم من Anter
| الملف | ملاحظة |
|---|---|
| `docai-dev.pfx` و `docai-dev.json` | شهادة Azure. **خلّيهم جنب بعض في نفس الفولدر**، وما ترفعهمش على git ولا تبعتهم لحد. |
| كلمة سر الـ PFX | هتوصلك **لوحدها** في رسالة منفصلة. |
| `ISTDocAi-TestDocs.zip` | ملفات للتجربة. |

DevSetup موجود جوه repo الـ ISTDocAi نفسه (`tools/`)، وهتشغّله من الـ solution زي ما هو مكتوب تحت. مش محتاج exe ولا publish.

## قبل ما تبدأ
1. **ثبّت:**
   - Visual Studio 2026.
   - .NET 10 SDK، الإصدار 10.0.401 أو أحدث.
   - SQL Server.
2. **اعرف اسم الـ SQL Server عندك.** اكتبه زي ما هو مكتوب في SSMS في خانة Server name بالظبط.
   - مش متأكد؟ شغّل في PowerShell: `Get-Service -Name 'MSSQL*'`
   - لو ظهر `MSSQLSERVER` يبقى تكتب **`.`** (نقطة بس). ما تكتبش `localhost`: على SQL Server الجديد بيكون TCP/IP مقفول، و`localhost` مش هتتوصل.
   - لو ظهر `MSSQL$SQLEXPRESS` يبقى تكتب `.\SQLEXPRESS`، وكده مع أي اسم تاني.
   - الاسم اللي بيبدأ أو بينتهي بـ `\` بيترفض في سؤال `SQL Server` وفي `--sql-server`. لو القيمة المحفوظة `.\` ودوست Enter عشان تستخدمها، الأداة هترفضها. شغّل الأمر تاني واكتب `.` للـ default instance، أو `.\NAME` لو الـ instance ليها اسم.
3. **اعمل clone للاتنين في أي مكان على جهازك:**
   - repo ISTDocAi، والرابط هتاخده من Anter.
   - الكيت على branch اسمه `Development`.
4. **اقفل الكيت** لو مفتوح في Visual Studio.

## التجهيز
1. شغّل DevSetup بطريقة من الاتنين:
   - **من Visual Studio:** افتح Visual Studio **كـ Administrator** (كليك يمين ← Run as administrator)، وافتح `ISTDocAi.sln`، واعمل `ISTDocAi.DevSetup` هو الـ Startup Project، ودوس **Ctrl+F5**.
   - **أو من Terminal مفتوح كـ Administrator** في فولدر الـ repo: `dotnet run --project tools/src/ISTDocAi.DevSetup`

   من غير أوامر هتظهر قائمة بالأرقام. اختار `1` عشان تجهّز الجهاز. ينفع تشغّله تاني. لو شغّلت الـ exe دبل كليك، ويندوز هيطلب صلاحية المسؤول عشان الأداة بتسطّب الشهادة وتضبط HTTPS. تقدر تستخدم أوامر السطر بدل القائمة، مثلاً `dotnet run --project tools/src/ISTDocAi.DevSetup -- --istdocai FOLDER --kit FOLDER`.
2. جاوب على الأسئلة:

   | السؤال | تكتب إيه |
   |---|---|
   | `ISTDocAi folder` | مسار فولدر ISTDocAi اللي فيه `ISTDocAi.sln` |
   | `Kit folder` | مسار فولدر `ForwardingUniFreight.Solution` أو `Forwarding.MvcApp` |
   | `Continue?` | `yes` |
   | `SQL Server [...]` | اسم الـ SQL Server بتاعك. **ما تدوسش Enter على القيمة الافتراضية**، دي اسم السيرفر عند Anter |
   | `ISTDocAi database login: 1) Windows 2) SQL login` | اختار `1` عشان يدخل بحساب ويندوز الحالي، أو `2` عشان يدخل باسم مستخدم وكلمة سر من SQL Server. لو الاتصال الحالي فيه `User ID` و`Integrated Security` مقفولة، Enter بيختار `2`. في باقي الحالات بيختار `1` |
   | `SQL login name` | بيظهر لو اخترت `2`. اكتب اسم الـ SQL login، أو دوس Enter عشان تستخدم الـ `User ID` الحالي لو موجود |
   | `SQL login password` | بيظهر لو اخترت `2`. كلمة السر بتظهر وإنت بتكتبها، وأول ما تدوس Enter بتتحوّل لنجوم. لو ظهر `(blank = keep current)`، دوس Enter عشان تحتفظ بكلمة السر المحفوظة لنفس اسم الدخول بالضبط. في غير الحالة دي لازم تكتب كلمة السر |
   | `PFX path` | مسار `docai-dev.pfx` |
   | `PFX password` | كلمة السر. بتظهر وإنت بتكتبها، وأول ما تدوس Enter بتتحوّل لنجوم |

   إعدادات الاتصال بداتابيز ISTDocAi بتتاخد من `appsettings.Local.json`، أو من `appsettings.Development.json` لو مفيش اتصال محدد في الملف المحلي. لو الإعدادات اتغيّرت، DevSetup بيحفظها في `appsettings.Local.json` بصلاحيات خاصة، والملف متجاهل في Git. لو غيّرت الدخول من SQL لـ Windows، DevSetup بيفعّل `Integrated Security` وبيشيل `User ID` و`Password`. اتصال داتابيز الكيت بيتحدد من `Web.config` بتاع الكيت.

   من سطر الأوامر، `--sql-server SERVER` بيحدد السيرفر، و`--sql-user NAME` بيختار SQL login وبيحدد اسم الدخول. DevSetup هيسألك عن كلمة السر حتى مع `--yes`. مفيش اختيار لتمرير كلمة السر في سطر الأوامر.

   تقدر تسحب الفولدر أو الملف من File Explorer وتسيبه جوه الشاشة السودا بدل ما تكتب المسار.
3. **لو داتابيز ISTDocAi لسه مش جاهزة، هيقف ويقولك:**
   `ACTION NEEDED: The ISTDocAi database does not exist yet or is not migrated.`
   أو `The ISTDocAi database has no AI models yet.`

   ودي حاجة طبيعية، لأن الداتابيز بتاعة ISTDocAi لسه ما اتعملتش. اعمل كده:
   1. افتح `ISTDocAi.sln` في Visual Studio.
   2. اختار profile **ISTDocAiLocal**، ودوس **F5**.
   3. استنى دقيقة لحد ما يقوم. هو بيعمل الداتابيز وبيسجّل موديلات الـ AI لوحده.
   4. اقفله.
   5. ارجع لقائمة DevSetup واختار `1` تاني. لو كملت في نفس الجلسة، مساري الفولدرات اللي الأداة قبلتهم هيبقوا الاختيار الافتراضي. المرة دي مش هيسألك عن الـ PFX لو الشهادة اتجهّزت.
4. **في الآخر لازم تشوف:**
   ```
   DONE development seed (opening pages added)
   DONE kit credentials
   OK Company database ... is FWD-UNF

   SETUP COMPLETE
     This computer is ready.
   ```
   لو شغّلت من القائمة، دوس **Enter** عشان ترجع للقائمة، واختار `0` للخروج.

## التجربة
1. شغّل ISTDocAi بـ F5 على profile **ISTDocAiLocal**.
2. افتح الكيت من الـ branch `Development`، وشغّله بـ F5.
3. فك `ISTDocAi-TestDocs.zip`، وجرّب **Extract with AI** على B/L أو Manifest منهم.

## لو حصلت مشكلة
- **`ACTION NEEDED`:** اعمل اللي مكتوب فيها، وافتح الـ exe تاني. الـ exe بيكمّل من غير ما يكرر اللي خلص.
- **`REFUSED`:** وقّف، وابعت نص الرسالة لـ Anter.
- **`PFX password is wrong`:** اتأكد من كلمة السر واكتبها تاني.
- **`Cannot connect to SQL Server`:** اتأكد من اسم الـ SQL Server وإنه شغال. لو كتبت `localhost` جرّب **`.`** بدلها (أو `.\اسم_الـinstance`).
- **ما تستخدمش `--rotate`** إلا لو Anter قالك.
- لو شغّلت DevSetup تاني بعد ترقية الموديلات، الموديلات الجديدة بتفضل شغّالة.

## بعد كل اختيار تعمل إيه
الأداة بتكتب `NEXT STEP` في الآخر، أو `SETUP COMPLETE` لو خلصت.

| النتيجة | اللي بعده |
|---|---|
| `1` وقف لأن الداتابيز مش موجودة | شغّل ISTDocAi مرة بـ profile ISTDocAiLocal، استنى دقيقة، اقفله، وبعدها `1` تاني |
| `1` أو `3` خلص | شغّل ISTDocAi والكيت وجرّب Extract with AI |
| `2` خلص | `1` لما الـ PFX يوصلك. الاستخراج مش هيشتغل قبلها |

## اختيارات تانية في القائمة

- `2` بيعمل التجهيز من غير شهادة Azure (`--skip-azure`). هيعرض إن خطوة Azure لسه محتاجة تتعمل.
- `3` هو `--rotate`. استخدمه لما الأداة تقول إن بيانات الاتصال المحفوظة مش متطابقة. بعد شرح العملية، لازم تكتب `REPLACE` قبل ما تبدأ. الأداة بتطلع API key وwebhook secret جداد، وبتحفظهم في الكيت، وبتحفظ الـ webhook مشفّر في الخدمة، وبتسجّل بصمة المفتاح واسم السر الجديد في داتابيز التطوير. النسخ الاحتياطية للملفات بتفضل محفوظة بخصوصية.
- `4` بيصدّر سكربتات SQL لفولدر تختاره (`--export-sql FOLDER`)، و`9` بيعرض كل أوامر السطر (`--help`).

# نشر الأدوات من نفس الـ solution

افتح `ISTDocAi.sln`، وخلي `ISTDocAi.Tools` هو Startup Project ودوس F5 أو Ctrl+F5. دي قائمة نشر بس؛ اختار الأداة أو All four. الناتج في `tools/publish/<Name>` وبيستبدل النسخة القديمة، فلازم تقفل الـ exe القديم الأول. لازم نسخة الريبو والـ .NET SDK يكونوا موجودين. All four بيكمل لو أداة فشلت وبيطبع ملخص. بعد النشر تقدر تفتح الفولدر أو تشغل الأداة.

من التيرمينال: `dotnet run --project tools/src/ISTDocAi.Tools -- publish all`، أو بدل `all` اكتب اسم الأداة: `DevSetup` / `ServerSetup` / `KitSetup` / `OperatorTool`. مفيش أسئلة في CLI. للـ Debug خلي مشروع الأداة نفسها Startup ودوس F5. DevSetup محتاج Visual Studio كـ Administrator.
