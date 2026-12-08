# Dell G15 5530 Kontrol Merkezi (`G15Control`)

Alienware Command Center (AWCC) yerine tasarlanmış, **WinRing0 / imzasız çekirdek sürücüsü kullanmayan**, **Windows Defender ve Riot Vanguard ile %100 uyumlu**, düşük RAM tüketimli (~35–55 MB) masaüstü termal/fan/performans kontrol merkezi.

## Temel Özellikler

- **5 Profil + Canlı Karşılaştırma Sekmesi:**
  - **Güç Tasarrufu:** BIOS `0xA5` (fallback `0xA3`), CPU Boost Kapalı (`0`), EPP `85/90%`, TCC `85°C (-15)`, RTX 4050 `≤ 1350 MHz`.
  - **Dengeli:** BIOS `0xA0` (Auto), Efficient Aggressive (`4`), EPP `45/50%`, TCC `90°C (-10)`, GPU serbest.
  - **Performans (Ana Oyun Modu):** BIOS `0xA1` (fan ömrünü koruyan akıllı eğri), Aggressive (`2`), EPP `15/25%`, TCC `90°C (-10)`, RTX 4050 `140W` serbest.
  - **Ultra / G-Mode:** BIOS `0xAB` + GameShift, Aggressive (`2`), EPP `0/0%`, TCC `95°C (-5)`, RTX 4050 `140W Max`.
  - **Özel (Custom):** Seçilebilir BIOS modu (`0x00` Manuel dahil), EPP, Boost, TCC ofset, GPU üst saat kilidi (`1200–3105 MHz`) ve 5 noktalı sıcaklık-fan eğrisi.
- **Bypass Edilemez Donanım Güvenlik Kilitleri (`ThermalSafetyEngine`):**
  - Özel modda `≥ 75°C → min %60 fan`, `≥ 85°C → min %85 fan` taban kilidi.
  - `CPU ≥ 93°C` veya `GPU ≥ 84°C` kesintisiz `3 sn` sürerse anında **Acil %100 G-Mode (`0xAB`)**; `CPU ≤ 82°C` ve `GPU ≤ 74°C` olana kadar histerezis ile bırakmaz.
  - `5 sn` sensör kopması, servis durması veya çökme anında otomatik **BIOS Auto (`0xA0`) + GPU saat kilidi sıfırlama (Fail-Safe)**.
- **AWCC Çakışma Kontrolü:** Uygulama içinden tek tıkla çakışan `DellTechHub` / `AWCCService` servislerini devre dışı bırakma ve geri açma (Intel `ipfsvc`, `ipf_uf`, `ipf_helper`, `dptftcs` termal servisleri korumalıdır, dokunulmaz).
- **Sıfır Kasma & Yeniden Başlatma Kalıcılığı:** Pencere kapatıldığında tepsiye iner (`%0 CPU` polling durdurma); Windows açılışında son profil (Ultra/G-Mode hariç → güvenli `Dengeli`) servis tarafından otomatik geri yüklenir.

## Kurulum (Format Sonrası Sıfır Windows — .NET veya PowerShell Gerekmez)

1. **Releases** sayfasından `G15Control-v1.0-win-x64.zip` paketini indirin.
2. ZIP dosyasını bir klasöre çıkarın.
3. **`Kur-Guncelle.bat`** dosyasına çift tıklayın ve UAC yönetici iznini onaylayın.

Kurulum otomatik olarak:
- `G15ControlService` servisini (`LocalSystem`, otomatik kurtarmalı) kurup başlatır.
- Masaüstü ve Başlat Menüsü kısayollarını (`Dell G15 Kontrol Merkezi`) oluşturur.
- Windows açılışında tepside sessiz başlatmayı kaydeder ve arayüzü açar.

## Kaldırma

- **`Kaldir.bat`** dosyasına çift tıklayın (UAC onaylayın).
- Açık arayüz kapatılır, servis kaldırılır, BIOS güvenli `0xA0 (Dengeli Auto)` moduna döndürülür, tüm kısayollar ve başlangıç kaydı temizlenir.

## Kaynaktan Derleme ve Paketleme (Geliştiriciler)

Gereksinim: `.NET 8 SDK` (`win-x64`)

```powershell
dotnet test -c Release
dotnet build G15Control.sln -c Release
powershell -ExecutionPolicy Bypass -File .\scripts\pack-release.ps1
```

Çıktı paketi: `dist\G15Control-v1.0-win-x64.zip`
