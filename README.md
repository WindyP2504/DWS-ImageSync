# DWS-ImageSync

Windows Service (.NET Framework 4.8) đẩy ảnh DWS (do WCS-FTP-DWS nhận qua FTP) lên Viettel Cloud Object Storage (S3), ghép ảnh với kiện trong DB WCS, lưu link S3 và **xóa ảnh local sau khi đã xác minh upload thành công**. API WMS được để chờ (`IWmsImageNotifier`, hiện tại không gửi gì).

## Luồng xử lý

```
Root/<IP DWS>/<yyyy-MM-dd>/<barcode1>+<barcode2>_<yyyyMMddHHmmss>.jpg
   │ Scanner  : đăng ký file đã ghi xong (bỏ qua .uploading) vào dbo.DWS_IMAGE_SYNC
   │ Matcher  : kiểm tra JPEG/PNG đủ (FFD9/IEND), tách barcode + giờ, tìm TrackId
   │            trong WCS_TRACK / WCS_TRACK_HIS (BARCODE hoặc WCS_PARCEL_FRAME.RequestParcelCode),
   │            CREATE_TIME trong ±Matching.WindowSeconds
   │ Uploader : PutObject (Content-MD5) → HEAD so size + ETag → lưu ObjectKey, S3Url
   │ WMS      : (để trống) đánh dấu Done
   └ Cleanup  : file vẫn đúng size + LastWriteTime đã upload → xóa; thư mục ngày cũ rỗng → xóa
```

Trạng thái (`Status`): 0 New → 1 ReadyToUpload → 2 Uploaded → 3 Done; 9 Failed (giữ file, xem tay).
Kết quả ghép (`MatchKind`): 1 Matched, 2 Unmatched (NoRead / không tìm thấy kiện), 3 Corrupt (ảnh cụt).

Object key trên S3:

| Loại | Key |
|---|---|
| Ghép được | `DWSA1/2026/12/18/<TrackId>_00402XG270032_160093715993-7F18_20261218005828.jpg` |
| Không ghép được | `unmatched/DWSA1/2026/12/18/<tên file>` |
| Ảnh cụt | `corrupt/DWSA1/2026/12/18/<tên file>` |

Ký tự ngoài `A-Z a-z 0-9 . _ -` (ví dụ `+`) được đổi thành `_`. Tên file gốc vẫn lưu trong DB.

**Hai luồng upload**: realtime (ảnh mới, ưu tiên) và backfill (ảnh cũ, từ ngày cũ nhất). Ảnh cũ chỉ được đăng ký dần (tối đa `Upload.BackfillMaxPending` chờ cùng lúc), có thể giới hạn MB/s và khung giờ, và mặc định không gửi WMS.

**An toàn khi xóa**: chỉ xóa khi DB đã ghi `Uploaded` sau khi S3 xác nhận đúng size/MD5. Upload lỗi → retry 10s, 30s, 1m, 2m, 5m, 10m, 30m…; quá `Upload.MaxRetries` → `Failed`, **không xóa**. Mất mạng / SQL lỗi / tắt máy giữa chừng → chạy lại tiếp tục từ DB.

## Cài đặt trên máy chạy thật

1. **SQL**: chạy `sql/01_DWS_IMAGE_SYNC.sql` trong DB WCS (chỉ tạo bảng mới `dbo.DWS_IMAGE_SYNC`, không sửa bảng WCS). Tùy chọn: `sql/02_OPTIONAL_WCS_TRACK_INDEXES.sql` nếu `WCS_TRACK_HIS` lớn (chạy giờ bảo trì).
2. **Build**: `.\Build.ps1 -RunTests -Deploy C:\DwsImageSync`
3. **Cấu hình** `C:\DwsImageSync\appsettings.json`:
   - `ImageRoot`: thư mục Root của WCS-FTP-DWS.
   - `ConnectionString`: DB WCS.
   - `S3.Bucket`: bucket (thử: `kv2-images-test`).
   - `Devices`: IP DWS → tên thư mục trên S3, mỗi IP một tên khác nhau (`192.168.100.30` → `DWSA1`, `192.168.100.31` → `DWSA2`). Hai DWS đều gửi mã `DWSA100` cho PLC nên `TrackDwsCode` để `null`; ảnh được ghép theo barcode + thời gian.
4. **Khóa S3** (mã hóa DPAPI theo máy, file `s3-secret.dat`, không bao giờ commit):
   ```powershell
   C:\DwsImageSync\DwsImageSync.exe set-secret --from-file C:\path\SecretKey.txt
   ```
   Sau đó có thể xóa `SecretKey.txt`.
5. **Kiểm tra** (không thay đổi gì): `DwsImageSync.exe check`
6. **Chạy thử không upload/không xóa**: `DwsImageSync.exe dry-run --from 2026-09-18 --to 2026-09-18` → CSV báo cáo ghép kiện. Nếu cột DeltaSeconds lệch đều (ví dụ đồng hồ DWS chậm), chỉnh `Matching.DwsClockOffsetSeconds`.
7. **Chạy trong cửa sổ**: `DwsImageSync.exe console` (Ctrl+C để dừng).
8. **Cài service** (Administrator): `C:\DwsImageSync\scripts\Install-Service.ps1 [-Credential (Get-Credential)]`, rồi `Start-Service DwsImageSync`.
   Tài khoản service cần: quyền đọc/xóa thư mục ảnh, login SQL (đọc bảng WCS, đọc/ghi `DWS_IMAGE_SYNC`), Internet.

## Theo dõi

- Log: `logs\yyyy-MM-dd.log` (giữ `Log.RetentionDays` ngày). Mỗi phút một dòng `SUMMARY`:
  `realtime waiting 0 | backfill waiting 200 (150 MB) | uploaded 85 in 60s (1.2 MB/s) | on disk 312450 files / 248 GB, ETA ~2d9h | ...`
- SQL: `sql/status.sql` (hàng đợi theo trạng thái, số upload theo ngày, lỗi gần nhất, tra link theo barcode).

## Cấu hình chính (`config/appsettings.json`)

| Khóa | Mặc định | Ý nghĩa |
|---|---|---|
| `Scan.RealtimeMaxAgeHours` | 6 | File cũ hơn → luồng backfill |
| `Matching.WindowSeconds` | 90 | Lệch tối đa giữa giờ trong tên file và `CREATE_TIME` |
| `Matching.DwsClockOffsetSeconds` | 0 | Cộng vào giờ trong tên file (bù đồng hồ DWS) |
| `Matching.RealtimeTimeoutMinutes` | 5 | Ảnh mới chờ kiện vào DB tối đa bao lâu |
| `Upload.RealtimeWorkers` / `BackfillWorkers` | 2 / 1 | Số luồng upload |
| `Upload.BackfillMaxMBps` | 0 | Giới hạn băng thông backfill (0 = không giới hạn) |
| `Upload.BackfillWindow` | "" | Ví dụ `22:00-06:00`; rỗng = cả ngày |
| `Upload.BackfillFromDate` | null | Bỏ qua thư mục ngày cũ hơn ngày này |
| `Cleanup.DeleteLocalAfterUpload` | true | Xóa ảnh local sau upload đã xác minh |
| `S3.ObjectAcl` | "" | `public-read` nếu WMS cần link mở công khai |
| `S3.PublicBaseUrl` | "" | Gốc link; rỗng = `ServiceUrl/Bucket` |
| `Measurement.UpdateImageUrlsJson` | false | Ghi thêm link vào `WCS_MEASUREMENT_UPLOAD.ImageUrlsJson` |
| `Wms.SendBackfill` | false | Gửi cả ảnh cũ sang WMS khi có API |

## Phát triển

- `.\Build.ps1 -Configuration Debug -RunTests`
- Test end-to-end tạo DB tạm trên `.\SQLEXPRESS` (đổi bằng biến môi trường `DWS_TEST_SQL`), chạy toàn bộ luồng với S3 giả, rồi xóa DB. Không có SQL thì test này được bỏ qua.
- Thêm WMS: viết một `IWmsImageNotifier` (ví dụ `HttpWmsNotifier`), cho phép `Wms.Mode` tương ứng trong `AppSettings.Validate` và tạo nó trong `Runtime.Create`.
