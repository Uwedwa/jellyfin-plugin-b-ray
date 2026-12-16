# Jellyfin B-Ray (X-Ray) — Teknik Mimari & Yol Haritası

## 1. Tamamlanan Özellikler (Mevcut Canlı Sistem)

### Oynatıcı & Arayüz (`Web/xray-overlay.js`)
- **Tam Ekran Sinematik Pause Overlay:** Duraklatıldığında Jellyfin'in üst ve alt OSD katmanlarını gizler; boş alana tıklayınca oynatmayı devam ettirir.
- **Native Üst & Alt Bar Hover:** Fare ekranın üst `90px` bölgesine gelince `.osdHeader` (geri oku, başlık, SyncPlay, Cast), alt `150px` bölgesine gelince `.videoOsdBottom` (Abyss CSS teması, Trickplay önizleme balonu, ilerletme/sarma, altyazı/ses/ayar menüleri) otomatik görünür.
- **Jellyfin Media Player (mpv) Desteği:** HTML5 `<video>` etiketi olmayan native mpv oynatıcısında `.btnPause` (`play_arrow` ↔ `pause`) ve `.osdPositionText` zamanı üzerinden tam destek.
- **Manuel Yenileme (`↻`) & Cooldown:** Başlık yanındaki yenileme ikonu `force=true` ile o saniyeyi sıfırdan tarar (`Taranıyor...` → yeşil `✓`). `Administrator` rolünde sınırsız, diğer kullanıcılarda sunucu taraflı `60s` cooldown uygulanır.

- **Geri Tuşu, Menü & `theme-videos` Koruması:** Açık menü/dialog varken (`bray-menu-open`) overlay tıklamaları geçirir; SPA `pushState` / geri butonu çıkışlarında ve `.backgroundContainer` / `.themeVideo` arka plan videolarında overlay tetiklenmez.
- **Animasyon & Anime Desteği:** `Animation`, `Anime`, `Animasyon` türlerinde veya `/anime/` yollarında yüz taraması atlanarak tüm kadro (`allCast`) gösterilir.

### Dağıtık Çoklu Worker Havuzu (Tdarr / Unmanic Mantığı) (`Configuration/`, `Services/XRayService.cs`, `Tasks/XRayPreScanTask.cs`)
- **"This Machine" Varsayılan Node:** Eklenti ayarlarında yerleşik `"This Machine"` (`http://127.0.0.1:8790`) kartı (Açık/Kapalı, paralel worker sayısı `1–8`, rol: `Live + Pre-Scan` / `Live Only` / `Pre-Scan Only`, kopyalanabilir Docker sidecar komutu).
- **Uzak Node Havuzu ("Add Remote Node"):** Dinamik uzak worker ekleme/silme, her node için ayrı `SemaphoreSlim(maxWorkers)` slot kotası, rol yönlendirmesi ve `/XRay/TestNodes` toplu sağlık testi.
- **Dinamik Katılım & Failover:** Bir node yanıt vermezse 30 saniyelik circuit-breaker ile otomatik devreden çıkar, işler aktif diğer node'lara akar; süre dolunca otomatik yeniden denenir.

### Hibrit 1-Saniye Analiz Motoru (`Services/XRayService.cs`, `Tasks/XRayPreScanTask.cs`)
- **Stale-While-Revalidate:** `/XRay/Cached` endpoint'i `<30ms` içinde en yakın önbellek kaydını (`±25s`) döner; tam o saniye kayıtlı değilse (`exact=false`) veya müzik kontrol edilmemişse `/XRay/Analyze` yuvarlama yapmadan tam o saniyeyi canlı analiz edip günceller.
- **Çok Geçişli & Stratejik Arka Plan Tarayıcısı:**
  - *Progressive (Varsayılan):* `15s → 5s → 1s` kademeli sıklaştırma ile tüm kütüphanede hızlı kapsama.
  - *Two-Pass:* Klasik `20s → 1s` iki geçiş.
  - *Scene-Change (Opsiyonel):* İlk geçişte `ffmpeg select='gt(scene,0.3)'` ile sahne değişim karelerini hedefleyip ardından `1s` ince tarama.
- **Sidecar JSON Sürümleme:** `.xray.json` dosyalarında `schema_version` (`1`) ve `model_version` (`buffalo_l`) takibi; model güncellendiğinde müzik verisini koruyarak yüz kayıtlarını otomatik yeniler.
- **Canlı Pause Önceliği & Disk Koruması:** Canlı pause geldiğinde arka plan taraması (`IsLivePauseActive`) anında beklemeye geçer. `.xray.json` sıkıştırılmış (`WriteIndented = false`) ve arka plan taramada her 20 yeni karede bir + bölüm bitiminde atomik `.tmp` üzerinden diske yazılır.
- **Müzik Tanıma İyileştirmeleri:** Ortalanmış ses penceresi (`pos - 6s .. pos + 6s`, toplam `12s`) + 5.1/7.1 surround içeriklerde ilk Shazam boş dönerse merkez (diyalog) kanalını çıkarıp sadece `FL+FR` kanallarıyla 1 kez yedek deneme.
- **Çoklu Açı Yüz Tanıma:** TMDB API anahtarı üzerinden oyuncu başına ek açı referansları + worker'da self-learning `.npy` önbellekleme.
- **Opsiyonel TVMaze Konuk Oyuncu Desteği & 2 Sekmeli Ayar Paneli:** Ayarlar `General & Recognition` ve `Worker Nodes` olarak iki sekmeye ayrıldı; TVMaze konuk oyuncu sorgusu isteğe bağlı hale getirildi.

### Dağıtım Notu
- Çalışan Jellyfin konteyneri üzerine `cp` ile DLL yazmak `.NET` mmap kaynak akışını bozar. Güncellemeler daima aynı dizinde geçici dosyaya kopyalanıp atomik `mv -f` ile uygulanır.

---

## 2. Planlanan Özellikler (Topluluk Sürümü Yol Haritası)

### Tek Tık / Tek Satır Uzak Worker Kurulumu
- **1 Satır Docker Komutu (Beszel Tarzı):** "Add Remote Node" ekranında token'ı gömülü hazır `docker run -d --restart unless-stopped -p 8790:8790 ghcr.io/<repo>/bray-worker:latest` komutu üretimi.
- **Opsiyonel SSH Auto-Deploy:** C# `SSH.NET` kütüphanesi ile eklenti arayüzünden `Host + User + Parola/SSH Key` girerek uzak makineye Docker worker'ı otomatik kurup başlatma (SSH kimlik bilgisi saklanmaz, yalnızca `WorkerUrl + Token` kaydedilir).

### İleri Seviye İyileştirmeler (Opsiyonel / Tartışılacak)
- **Canlı Tarama Durumu & ETA Başlığı:** Eklenti ayarlarının en üstünde anlık durum kartı; aktif işlenen dosya/bölüm adı, Progressive modda hangi kademede olduğu (`15s` / `5s` / `1s`), ilerleme yüzdesi ve tahmini kalan süre (**ETA**) gösterimi.
- **Yapılandırılabilir Log Tutma & Saklama Süresi:** Pre-scan, canlı analiz ve worker hataları için kalıcı log kaydı; ayarlardan seçilebilir log saklama süresi (`24 saat`, `72 saat`, `7 gün` vb.) ve arayüz içi log görüntüleyici.
- GitHub topluluk deposu yayını (Jellyfin Plugin Manifest + GHCR multi-arch `amd64`/`arm64` worker Docker imajı).
