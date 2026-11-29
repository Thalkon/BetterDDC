# BetterDDC (Windows 11)

**ClickMonitorDDC**'nin donanımsal DDC/CI motoru ile **BetterDisplay**'in modern kullanım deneyimini birleştiren native Windows 11 sistem tepsisi uygulaması.

## Özellikler

- **Donanımsal Parlaklık & Kontrast (DDC/CI + WMI):** Harici monitörlerde `dxva2.dll` (VCP `0x10`, `0x12`), dahili dizüstü ekranlarında ise WMI üzerinden doğrudan panel kontrolü.
- **Donanımsal Monitör Sesi & Medya Tuşu Yakalama (VCP `0x62` / `0x8D`):** Klavyenizdeki Ses Aç / Kıs / Sessiz medya tuşlarını aktif monitörün dahili hoparlörüne yönlendirir.
- **Sub-zero Yazılımsal Dimming (`-50%` .. `0%`):** Donanımsal parlaklık `%0`'a indiğinde bile ekranı gece kullanımı için Gamma LUT (`SetDeviceGammaRamp`) üzerinden daha fazla kısar.
- **Renk Sıcaklığı (Sıcaklık / Kelvin):** Her monitör için bağımsız gece sıcaklığı ayarı.
- **BetterDisplay Tarzı Yüzen OSD:** Kısayollarla parlaklık veya ses değiştirdiğinizde aktif monitörün altında modern Windows 11 OSD göstergesi açılır.
- **Akıllı I2C Yazma Kuyruğu:** Kaydırıcıları hızlıca sürüklerken monitörün DDC/CI veri yolunu kilitlemeden akıcı güncelleme sağlar.

## Varsayılan Kısayollar

| Kısayol | İşlev |
| :--- | :--- |
| `Ses Aç / Kıs / Sessiz` (Medya Tuşları) | Aktif monitörün donanımsal DDC/CI sesini kontrol eder |
| `Ctrl + Alt + ↑ / ↓` | Aktif monitör parlaklığı (`-50%` .. `100%`) |
| `Ctrl + Alt + ← / →` | Aktif monitör donanımsal sesi (`0%` .. `100%`) |
| `Ctrl + Alt + M` | Aktif monitör sesini kapat / aç (Mute) |

## Windows 11 Üzerinde Derleme

Gereksinim: **.NET 8.0 SDK**

```cmd
cd apps\BetterDDC
dotnet publish -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true -o dist
```

Tek parça çalıştırılabilir dosya `dist\BetterDDC.exe` olarak oluşturulur.
