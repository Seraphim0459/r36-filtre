# R36 Filtre

Rampage R36 Drop kulaklıkta bilgisayar sesinin mikrofona sızmasını azaltan küçük bir Windows uygulaması.

## Sorun

R36 Drop'ta (USB kumandalı sürüm) kulaklıktan çalan her şey — oyun, müzik, karşı tarafın kendi sesi — mikrofondan geri gider. Görüşmedeki kişi sizi hoparlörden dinliyormuşsunuz gibi duyar. Sebep ayar değil, donanım: kablonun içinde hoparlörler ile mikrofon aynı dönüş hattını paylaşıyor ve çalan ses elektriksel olarak mikrofon hattına karışıyor. Küçük mikrofonu söktüğünüzde bile sızıntı sürer.

## Ne yapıyor

Uygulama, bilgisayarın kulaklığa gönderdiği sesi bildiği için onun mikrofondaki kopyasını silebiliyor:

1. Kulaklığa giden sesin kopyasını alır (WASAPI loopback).
2. Mikrofonu dinler; içinde sizin sesiniz ve sızan ses karışıktır.
3. Sızan kısmı sürekli öğrenen bir filtreyle çıkarır, kalan kırıntıyı frekans frekans kısar.
4. Temiz sesi **R36 Filtreli Mikrofon** adlı sanal bir mikrofona verir. Discord, Zoom, Teams vb. uygulamalarda mikrofon olarak onu seçersiniz.

Ses kaydedilmez, hiçbir yere gönderilmez; her şey bilgisayarın içinde olur. Sesinize yaklaşık 5 ms gecikme eklenir. Filtre açıkken işlemcinin tek bir çekirdeğinin yaklaşık %10'unu kullanır.

## Ne kadar işe yarıyor

Tek bir bilgisayarda, tek bir R36 ile, test sesleri ve müzik çalarak ölçüldü:

- Yüksek seste sızıntı **16–27 dB** azalıyor (tipik 23 dB; genlik olarak yaklaşık %85–95).
- Müzik çalarken konuşma seviyesi 1 dB'den az düşüyor; hiçbir şey çalmıyorken ses değişmeden geçiyor.

Sızıntıyı sıfırlamaz. Ses sonuna kadar açıkken ve siz susarken karşı taraf hafif bir kalıntı duyabilir. Başka bir bilgisayarda rakamlar farklı çıkabilir.

## Kurulum

1. [Releases](../../releases) sayfasından `R36.Filtre.Kurulum.exe` dosyasını indirip çalıştırın. Yönetici izni istemez. "Windows açılınca otomatik başlat" kutusu boş gelir; isterseniz işaretleyin ya da sonra uygulamanın ayarlarından (⚙) açın.
2. Uygulama açılınca alttaki **R36 Filtreli Mikrofon'u kur** butonuna basın. Bu, [VB-CABLE](https://vb-audio.com/Cable/) sanal ses sürücüsünü VB-Audio'nun kendi sitesinden indirir ve onun kurulum penceresini açar; orada yönetici iznini verip **Install Driver**'a basın.
3. Bilgisayarı yeniden başlatın (sürücü kurulumundan sonra gerekli).
4. R36 Filtre'yi açın; anahtar **Açık** olunca görüşme uygulamanızda mikrofon olarak **R36 Filtreli Mikrofon**'u seçin.

Gerekenler: Windows 10/11 (64 bit) ve USB kumandasıyla takılı bir R36 Drop.

### Bilmeniz gerekenler

- **Sadece R36 Drop'un USB kumandasıyla çalışır.** Kulaklığı donanım kimliğinden (`VID_0D8C&PID_0012`) tanır; bulamazsa Windows'taki "USB Audio Device" adına bakar.
- Kulaklık çıkarılırsa uygulama bekler, yeniden takılınca filtreyi kendiliğinden açar.
- Sanal mikrofonu adından değil sürücüsünden tanır. Bilgisayarda zaten VB-CABLE varsa, siz **R36 Filtreli Mikrofon'u kur** butonuna basıp onay verene kadar ona dokunmaz ve onu kullanmaz. Onay verince adını "R36 Filtreli Mikrofon" yapar; Windows adı "CABLE Output"a geri çevirirse yeniden düzeltir, sizin verdiğiniz başka bir ada dokunmaz.
- **Program imzalı değil.** Windows "bilinmeyen yayıncı" uyarısı gösterebilir. Antivirüsünüz de "mikrofona erişmeye çalışıyor" diye sorabilir; program bir mikrofon filtresi olduğu için bu beklenen bir sorudur.
- **VB-CABLE ayrı bir üründür** (VB-Audio, bağış destekli). Bu depo onu içermez; kurulum sırasında resmi sitesinden indirilir.
- Kaldırmak için Windows'un "Yüklü uygulamalar" listesini kullanın. VB-CABLE'ı programın Kurulum butonu kurduysa o da birlikte kaldırılır (Windows yönetici izni sorar). Önceden kendiniz kurduğunuz bir VB-CABLE'a dokunulmaz.

## Kullanım

- **Anahtar:** filtreyi açar/kapatır. Açıkken Windows'un varsayılan mikrofonu R36 Filtreli Mikrofon olur, kapanınca kulaklığın kendi mikrofonuna döner.
- **Küçült:** uygulama sağ alttaki bildirim alanına iner, filtre çalışmaya devam eder.
- **Çarpı:** uygulama tamamen kapanır, filtre durur.
- **Ayar simgesi (⚙):** Windows açılınca arka planda otomatik başlatma.

## Kaynaktan derleme

Gerekenler: yalnızca [Inno Setup 6](https://jrsoftware.org/isinfo.php). Uygulama C# ile yazıldı; derleyicisi Windows'la (.NET Framework 4) birlikte gelir.

```powershell
.\build.ps1
```

Çıktı: `dist\R36 Filtre Kurulum.exe`. Uygulamanın tamamı tek bir exe'dir; pencere, filtre motoru (`--engine`), filtrenin kendi kendini kontrol testi (`--selftest`) ve kaldırırken sanal kabloyu silen yardımcı (`--remove-cable`) aynı dosyadadır.

| Dosya | İçerik |
|---|---|
| `src/Filter.cs` | Filtre algoritması ve kendi kendini kontrol testi |
| `src/Engine.cs` | Ses motoru, onu açık tutan gözetmen, sanal kablonun kurulumu |
| `src/Audio.cs` | Windows ses arayüzü (WASAPI, aygıt listesi, varsayılan mikrofon) |
| `src/R36Filtre.cs` | Pencere ve bildirim alanı simgesi (WinForms) |
| `setup.iss` | Inno Setup kurulum tarifi |

Yayından önceki deneme sürümleri filtreyi Python ve PowerShell ile çalıştırıyordu; o kod git geçmişinde duruyor. C# sürümü aynı algoritmanın satır satır çevirisidir: aynı ses kayıtları iki sürümden geçirildiğinde çıktılar arasındaki fark 10⁻¹² mertebesinde, yani duyulamayacak kadar küçüktür.

## Nasıl çalışıyor (kısaca)

Sızıntı, çalan sesin kısılmış ve yaklaşık 24 ms gecikmiş bir kopyasıdır; ama zamanlaması saniyeler içinde kayar ve bir kısmı doğrusal değildir. Filtre bu yüzden iki aşamalıdır:

- **Çıkarma:** frekans alanında çalışan, sürekli uyarlanan bir filtre (NLMS). Sol/sağ kanalın yanında bunların doğrultulmuş hallerini de referans alır. Konuşmanız filtreyi bozmasın diye, arka planda öğrenen bir kopya ancak ölçülebilir biçimde daha iyiyse devreye alınır.
- **Bastırma:** çıkarmadan sonra kalan sızıntıyı, sesinizin örtmediği frekanslarda kısar (konferans sistemlerindeki yankı bastırıcılar gibi).

Ayrıntılar ve ölçüm notları `src/Filter.cs` içindeki açıklamalarda.

## Lisans

[GNU GPL v3](LICENSE). Kodu kullanabilir, değiştirebilir ve dağıtabilirsiniz; değiştirilmiş sürümleri dağıtırsanız onların da kaynak kodunu aynı lisansla açmanız gerekir.
