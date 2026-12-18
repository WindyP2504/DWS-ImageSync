# DWS-ImageSync

Windows Service (.NET Framework 4.8) đẩy ảnh DWS (do WCS-FTP-DWS nhận qua FTP) lên Viettel Cloud Object Storage (S3), ghép ảnh với kiện trong DB WCS, lưu link S3 và **xóa ảnh local sau khi đã xác minh upload thành công**. Sau khi upload, gửi số đo + link ảnh sang WSS bằng API-2 `POST /wss/api/v1/parcel/measurement` (bật bằng `Wms.Mode = "Measurement"`).

## Luồng xử lý

```
Root/<IP DWS>/<yyyy-MM-dd>/<barcode1>+<barcode2>_<yyyyMMddHHmmss>.jpg
   │ Scanner  : đăng ký file đã ghi xong (bỏ qua .uploading) vào dbo.DWS_IMAGE_SYNC
   │ Matcher  : kiểm tra JPEG/PNG đủ (FFD9/IEND), tách barcode + giờ, tìm TrackId
   │            trong WCS_TRACK / WCS_TRACK_HIS (BARCODE hoặc WCS_PARCEL_FRAME.RequestParcelCode),
   │            CREATE_TIME trong ±Matching.WindowSeconds
   │ Uploader : PutObject (Content-MD5) → HEAD so size + ETag → lưu ObjectKey, S3Url
   │ WMS      : POST API-2 (parcel_code, measurement_time_in_ms, weight, height, width, length, urls) → Done
   │ Archive  : ảnh Done → chuyển kiện WCS_TRACK → WCS_TRACK_HIS (PLC không gửi CONFIRM)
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

## Triển khai trên server thật

Các lệnh bên dưới chạy trong PowerShell trên **server**. Thư mục cài mẫu là `C:\DwsImageSync`; DB mẫu là `KV2_WCS` trên `.\SQLEXPRESS` (giống `App.config` của WCS). Đổi lại nếu server khác.

### 0. Chuẩn bị
- Server có .NET Framework 4.8, ra được Internet tới `https://s3-north1.viettelidc.com.vn` (cổng 443) và tới WSS (`172.17.43.36:9800`).
- Biết thư mục ảnh thật của WCS-FTP-DWS: là ô **Root** trên giao diện WCS-FTP-DWS (mặc định `<thư mục WCS-FTP-DWS.exe>\DWS-Images`). Trong đó phải có các thư mục `192.168.100.30`, `192.168.100.31`, mỗi thư mục có các thư mục ngày `yyyy-MM-dd`.
- Có file `SecretKey.txt` (khóa S3). Không gửi file này qua chat/email, không đưa vào git.

### 1. Build gói cài (trên máy dev)
```powershell
.\Build.ps1 -Configuration Release -RunTests -Deploy E:\deploy\DwsImageSync
```
Copy cả thư mục `E:\deploy\DwsImageSync` sang server thành `C:\DwsImageSync`. Gói gồm `DwsImageSync.exe`, các DLL, `appsettings.json`, `sql\`, `scripts\`.

### 2. Backup DB WCS
Service tạo bảng mới và **chuyển kiện từ `WCS_TRACK` sang `WCS_TRACK_HIS`**, nên backup trước:
```powershell
sqlcmd -S .\SQLEXPRESS -E -Q "BACKUP DATABASE [KV2_WCS] TO DISK = N'C:\Program Files\Microsoft SQL Server\MSSQL16.SQLEXPRESS\MSSQL\Backup\KV2_WCS_before_DwsImageSync.bak' WITH COPY_ONLY, INIT, CHECKSUM"
```
(Đường dẫn backup là thư mục Backup của instance; với SQL bản khác, đổi `MSSQL16.SQLEXPRESS` cho đúng.)

### 3. Sửa SQL
Chạy lần lượt (bằng `sqlcmd` hoặc mở file trong SSMS và Execute trên DB WCS). Các script chạy lại nhiều lần không sao.

| Script | Bắt buộc | Tác dụng |
|---|---|---|
| `sql\01_DWS_IMAGE_SYNC.sql` | Có | Tạo bảng `dbo.DWS_IMAGE_SYNC` và index. Không sửa cấu trúc bảng WCS. |
| `sql\02_OPTIONAL_WCS_TRACK_INDEXES.sql` | Nên | Index `CREATE_TIME` trên `WCS_TRACK` và `WCS_TRACK_HIS` (ghép ảnh và job chuyển kiện nhanh hơn). Bảng HIS lớn thì chạy ngoài giờ cao điểm. |
| `sql\03_SERVICE_PERMISSIONS.sql` | Khi cần | Cấp quyền SQL cho tài khoản chạy service. Bỏ qua nếu tài khoản đó đã là sysadmin/db_owner. Sửa `@Login` trong file trước khi chạy. |

```powershell
sqlcmd -S .\SQLEXPRESS -d KV2_WCS -E -b -i C:\DwsImageSync\sql\01_DWS_IMAGE_SYNC.sql
```
```powershell
sqlcmd -S .\SQLEXPRESS -d KV2_WCS -E -b -i C:\DwsImageSync\sql\02_OPTIONAL_WCS_TRACK_INDEXES.sql
```
```powershell
sqlcmd -S .\SQLEXPRESS -d KV2_WCS -E -b -i C:\DwsImageSync\sql\03_SERVICE_PERMISSIONS.sql
```

Quyền service cần: đọc/ghi/xóa `DWS_IMAGE_SYNC`; đọc, sửa, xóa `WCS_TRACK`; đọc, thêm `WCS_TRACK_HIS` và `ALTER` (để giữ nguyên Id khi chuyển, `IDENTITY_INSERT`); đọc `WCS_PARCEL_FRAME`.

Khi tự gõ câu `UPDATE`/`DELETE` trên `DWS_IMAGE_SYNC` bằng `sqlcmd`, thêm tham số `-I` (bảng có filtered index, cần `QUOTED_IDENTIFIER ON`).

### 4. Lưu khóa S3
Khóa được mã hóa theo **từng máy** (DPAPI), nên phải chạy trên chính server; không copy `s3-secret.dat` từ máy khác.
```powershell
C:\DwsImageSync\DwsImageSync.exe set-secret --from-file C:\path\SecretKey.txt
```
Xong thì xóa `SecretKey.txt`.

### 5. Sửa `C:\DwsImageSync\appsettings.json`

| Khóa | Giá trị trong gói | Cần làm |
|---|---|---|
| `ImageRoot` | `C:\WCS-FTP-DWS\DWS-Images` | **Bắt buộc sửa** thành ô Root của WCS-FTP-DWS. |
| `ConnectionString` | `.\SQLEXPRESS`, DB `KV2_WCS` | Sửa nếu DB WCS ở chỗ khác. |
| `Devices` | `.30` → `DWSA1`, `.31` → `DWSA2` | Tên khóa phải trùng tên thư mục IP thật. Mọi thư mục cùng cấp đều bị coi là thiết bị (thư mục lạ lên S3 thành `IP-...`), nên dọn thư mục thừa trong Root trước. |
| `S3.Bucket` | `kv2-images-test` | Đổi sang bucket chính thức khi có. |
| `S3.KeyPrefix` | `""` | Đặt `"test/"` nếu muốn lần chạy đầu tách riêng trên bucket. |
| `S3.ObjectAcl` | `""` (private) | `public-read` nếu WSS cần mở link không cần khóa (hiện link private trả 403). |
| `Wms.Mode` | `None` | `Measurement` để gửi API-2 cho WSS. Xem lưu ý bên dưới. |
| `Upload.BackfillFromDate` | `null` (mọi ngày) | Ví dụ `"2026-12-01"` để đẩy ảnh cũ dần dần, lùi ngày sau. |
| `Upload.BackfillWindow` | `""` (cả ngày) | Ví dụ `"22:00-06:00"` để chỉ đẩy ảnh cũ ban đêm. |
| `Upload.BackfillMaxMBps` | `0` | Giới hạn băng thông ảnh cũ, ví dụ `2`. |
| `Archive.StaleTrackHours` | `24` | Lần đầu chạy sẽ chuyển **toàn bộ kiện cũ hơn 24 giờ** đang nằm trong `WCS_TRACK` sang HIS. Đặt `0` nếu chưa muốn. |

Lưu ý `Wms.Mode = None`: ảnh vẫn lên S3 và kiện vẫn được chuyển sang HIS, nhưng **WSS không nhận được gì và sau này cũng không gửi bù**. Chỉ để `None` khi chủ động không gửi WSS; nếu đã thống nhất API-2 với WSS thì bật `Measurement` ngay từ đầu.

### 6. Kiểm tra (không thay đổi dữ liệu)
```powershell
C:\DwsImageSync\DwsImageSync.exe check
```
Tất cả dòng phải `[OK]`. Đối chiếu danh sách `DWS <IP> -> <tên>` với thư mục thật.

### 7. Chạy thử ghép ảnh (không upload, không xóa)
```powershell
C:\DwsImageSync\DwsImageSync.exe dry-run --from 2026-12-17 --to 2026-12-18
```
Mở file CSV kết quả: tỉ lệ Matched phải cao. Nếu cột `DeltaSeconds` lệch đều một phía (đồng hồ DWS lệch), chỉnh `Matching.DwsClockOffsetSeconds`.

### 8. Chạy thử trong cửa sổ 15 phút
```powershell
C:\DwsImageSync\DwsImageSync.exe console --run-for 900
```
Trong lúc chạy:
- Log `C:\DwsImageSync\logs\yyyy-MM-dd.log`: mỗi ảnh có `UPLOAD`, (`WMS` nếu bật), `ARCHIVE`.
- Chạy các câu trong `sql\status.sql` (hàng chờ, lỗi gần nhất).
- Mở bucket trong CS Browser xem ảnh mới.
- Thư mục ảnh vơi dần; WCS vẫn chia bình thường.

### 9. Cài Windows Service
Mở PowerShell **Run as Administrator**:
```powershell
C:\DwsImageSync\scripts\Install-Service.ps1
```
```powershell
Start-Service DwsImageSync
```
Mặc định service chạy bằng LocalSystem (`@Login = NT AUTHORITY\SYSTEM` ở bước 3). Muốn chạy bằng tài khoản khác: `Install-Service.ps1 -Credential (Get-Credential)`; tài khoản đó cần quyền đọc/xóa thư mục ảnh và quyền SQL ở bước 3. Service khởi động tự động (delayed) cùng Windows và tự chạy lại khi lỗi.

Kiểm tra:
```powershell
Get-Service DwsImageSync
```
và xem log như bước 8.

### 10. Vận hành
- Đổi cấu hình: sửa `appsettings.json` rồi `Restart-Service DwsImageSync`.
- Cập nhật bản mới: build lại như bước 1, `Stop-Service DwsImageSync`, chép đè file vào `C:\DwsImageSync` **trừ** `appsettings.json` và `s3-secret.dat` (hoặc chạy `Build.ps1 -Deploy C:\DwsImageSync` nếu build ngay trên server), rồi `Start-Service DwsImageSync`.
- Dừng khẩn: `Stop-Service DwsImageSync`. Ảnh chưa upload vẫn nằm trên đĩa; chạy lại sẽ xử lý tiếp, không trùng.
- Gỡ: `C:\DwsImageSync\scripts\Uninstall-Service.ps1` (Administrator). Log, cấu hình, khóa và bảng SQL được giữ lại.
- Kiện đã chuyển sang HIS giữ nguyên Id và các cột; nếu cần quay lại hoàn toàn, khôi phục bản backup ở bước 2.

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
| `Wms.Mode` | None | `Measurement` = gọi API-2; `None` = không gửi, chỉ đóng bản ghi |
| `Wms.Url` | | Ví dụ `http://172.17.43.36:9800/wss/api/v1/parcel/measurement` |
| `Wms.TimeoutSeconds` | 10 | Quá thời gian → thử lại theo backoff |
| `Wms.Headers` | `Cookie: SERVERID=A` | Header thêm, giống bản WCS cũ |
| `Wms.MeasurementTime` | TrackCreateTime | `TrackCreateTime` (giờ WCS nhận QUERY) hoặc `ImageCaptureTime` (giờ trong tên ảnh + `Matching.DwsClockOffsetSeconds`) |
| `Wms.SkipBarcodes` | NOREAD, NO_READ, … | Kiện có `WCS_TRACK.BARCODE` thuộc danh sách này không được gửi |
| `Wms.SendBackfill` | false | Gửi cả ảnh cũ (backfill) sang WSS |
| `Archive.MoveTrackOnDone` | true | Chuyển kiện sang `WCS_TRACK_HIS` khi ảnh của nó Done |
| `Archive.AssumeSorted` | true | Coi như đã chia: `ACTUAL_DEST = ALLOC_DEST`, `SORT_STATE = 1` (nếu đang trống) |
| `Archive.StaleTrackHours` | 24 | Kiện quá số giờ này mà không còn ảnh đang xử lý cũng được chuyển; 0 = tắt |
| `Archive.BatchSize` | 200 | Số kiện mỗi lần chuyển của job dự phòng |
| `Archive.UnsentGraceSeconds` | 120 | Kiện `SEND_STATUS = 0` chỉ được chuyển sau ngần này giây kể từ `CREATE_TIME` |
| `Wms.MaxRetries` | 30 | Hết số lần thử → Status 9 (ảnh vẫn được xóa vì đã có trên S3) |

## Chuyển kiện sang WCS_TRACK_HIS

PLC ở KV2 không gửi CONFIRM, nên WCS không tự chuyển kiện. DwsImageSync làm việc này:

1. **Khi ảnh Done** (đã lên S3 và đã gửi WSS, hoặc không cần gửi): trong cùng transaction với việc đánh dấu Done, kiện được chuyển nếu WCS đã xong với nó (`SEND_STATUS = 1`, hoặc `SEND_STATUS = 0` đã quá `UnsentGraceSeconds`).
2. **Job dự phòng** (mỗi `IntervalSeconds`): kiện có `CREATE_TIME` cũ hơn `StaleTrackHours`, `SEND_STATUS` 0/1 và không còn ảnh nào đang xử lý (Status 0/1/2) → chuyển theo lô `BatchSize`. Đây là các kiện không có ảnh, NoRead, ảnh hỏng, upload/WSS lỗi.

Cách chuyển giống đường CONFIRM của WCS: `SEND_STATUS = 2`, copy sang `WCS_TRACK_HIS` cùng Id (IDENTITY_INSERT, đủ các cột hai bảng cùng có, gồm `DWS_CODE`), xóa khỏi `WCS_TRACK`. `SHOW_MSG` giữ nguyên. Dòng đang bị WCS khóa được bỏ qua (READPAST) và lần sau xử lý.

Lần chạy đầu trên máy thật, job dự phòng sẽ chuyển dần các kiện cũ đang nằm trong `WCS_TRACK` (200 kiện mỗi lượt, lượt kế tiếp chạy ngay nếu còn). Muốn tắt: `MoveTrackOnDone = false` và `StaleTrackHours = 0`.

## Chạy thử với WSS giả lập

`tools/WssSimulator` là WSS chạy local (không cần quyền admin):

- **API-1** `GET /wss/api/v1/chute/parcel/destination?parcel_code=B1|B2&...`: trả **một** mã, là mã có máng theo `Routes` trong `wss-sim.json`; không mã nào có máng thì trả một mã bất kỳ (`NoRouteBarcode`: First/Last) với way `-1`. WSS chỉ "giữ" mã đã trả.
- **API-2** `POST /wss/api/v1/parcel/measurement`: kiểm tra đủ 7 trường, kiểu dữ liệu, URL, và `parcel_code` có phải mã API-1 đã trả không. Ghi vào `sim-data/api2-measurement.jsonl`. `Api2Mode` = Ok / Flag0 / Http500 / Timeout để thử retry.
- **seed**: đóng vai WCS cho từng ảnh trong thư mục: hỏi API-1 bằng chuỗi mã nối `|`, ghi `WCS_TRACK` + `WCS_PARCEL_FRAME` đúng như `ParcelProcessor` của WCS. Cân nặng / kích thước là số giả, cố định theo tên ảnh.

Chạy cả luồng (DB riêng `KV2_WCS_SIMTEST`, ảnh được copy nên ảnh gốc không bị xóa, upload lên bucket thật với prefix `simtest/`):

```powershell
.\tools\WssSimulator\Run-SimTest.ps1
.\tools\WssSimulator\Run-SimTest.ps1 -Api2Mode Http500 -RunSeconds 60
```

Kết quả, log và dữ liệu giả lập nằm trong `simtest-run\<thời gian>\` (không commit).

## Phát triển

- `.\Build.ps1 -Configuration Debug -RunTests`
- `DwsImageSync.exe console --run-for 60` tự dừng sau 60 giây (dùng cho script test).
- Test end-to-end tạo DB tạm trên `.\SQLEXPRESS` (đổi bằng biến môi trường `DWS_TEST_SQL`), chạy toàn bộ luồng với S3 giả, rồi xóa DB. Không có SQL thì test này được bỏ qua.
- WSS API-2 nằm ở `src/DwsImageSync.Core/Wms/WmsNotifier.cs` (`WssMeasurementClient`). Test dùng một máy chủ HTTP giả trên 127.0.0.1, không gọi WSS thật.

## Gửi WSS (API-2)

Mỗi ảnh đã upload của kiện đã ghép (`MatchKind = 1`) tạo một lần gửi:

```json
{ "parcel_code": "<WCS_TRACK.BARCODE>", "measurement_time_in_ms": 1766019531000,
  "weight": 9060, "height": 263, "width": 281, "length": 482,
  "urls": ["https://s3-north1.viettelidc.com.vn/kv2-images-test/DWSA1/2026/12/18/..."] }
```

- `parcel_code` là mã WSS đã chọn ở API-1 (WCS ghi vào `WCS_TRACK.BARCODE`).
- Cân nặng / kích thước là giá trị thô của WCS (gram, mm), giống bản WCS cũ đã gửi.
- `urls` gồm mọi ảnh đã upload của kiện đó; kiện có 2 ảnh sẽ được gửi 2 lần, lần sau có đủ 2 link.
- Thành công khi HTTP 2xx và (nếu body có `flag`) `flag = "1"`. Lỗi / timeout / flag khác 1 → thử lại theo backoff, ghi `LastError`.
- Không gửi: ảnh Unmatched/Corrupt, kiện NoRead (`Wms.SkipBarcodes`), ảnh backfill (trừ khi `Wms.SendBackfill`).
- `DwsImageSync.exe check` chỉ thử mở kết nối TCP tới WSS, không POST dữ liệu.
- Log request/response nằm trong `logs/yyyy-MM-dd.log`, nhãn `WMS`.
