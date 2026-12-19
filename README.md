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
| Ghép được | `DWSA1/2026-12-18/160093715993-7F18.jpg`: tên = `WCS_TRACK.BARCODE` (mã WSS trả ở API-1) |
| Ảnh thứ 2, 3 của kiện, hoặc cùng mã quét lại trong ngày | `160093715993-7F18_2.jpg`, `_3.jpg` … (không ghi đè ảnh đã có trên S3) |
| Không ghép được | `unmatched/DWSA1/2026-12-18/<tên file>` |
| Ảnh cụt | `corrupt/DWSA1/2026-12-18/<tên file>` |

Ký tự ngoài `A-Z a-z 0-9 . _ -` (ví dụ `+`) được đổi thành `_`. Tên file gốc vẫn lưu trong DB (`DWS_IMAGE_SYNC.FileName`). Kiện không có barcode dùng được (rỗng, NOREAD…) giữ kiểu tên cũ `<TrackId>_<tên file gốc>`. Ảnh bị upload lại (file thay đổi) giữ nguyên tên đã dùng.

**Hai luồng upload**: realtime (ảnh mới, ưu tiên) và backfill (ảnh cũ, từ ngày cũ nhất). Ảnh cũ chỉ được đăng ký dần (tối đa `Upload.BackfillMaxPending` chờ cùng lúc), có thể giới hạn MB/s và khung giờ, và mặc định không gửi WMS.

**An toàn khi xóa**: chỉ xóa khi DB đã ghi `Uploaded` sau khi S3 xác nhận đúng size/MD5. Upload lỗi → retry 10s, 30s, 1m, 2m, 5m, 10m, 30m…; quá `Upload.MaxRetries` → `Failed`, **không xóa**. Mất mạng / SQL lỗi / tắt máy giữa chừng → chạy lại tiếp tục từ DB.

## Triển khai trên server thật

Ví dụ dưới đây: thư mục cài `C:\DwsImageSync`, DB `KV2_WCS` trên `.\SQLEXPRESS`. Lệnh chạy trong PowerShell **Run as Administrator**.

### 1. Chép chương trình
Trên máy dev: `.\Build.ps1 -Configuration Release -RunTests -Deploy E:\deploy\DwsImageSync`, rồi chép cả thư mục đó sang server thành `C:\DwsImageSync` (có sẵn `appsettings.json`, `sql\`, `scripts\`).

### 2. Sửa `C:\DwsImageSync\appsettings.json`
- `S3.AccessKey`, `S3.SecretKey`: Access Key ID và Secret Key Viettel cấp (trong `SecretKey.txt`: `SecretName` là Access Key ID). Phải điền đủ cả hai. Khóa nằm dạng chữ thường: không gửi file này cho người khác, không commit, chỉ để trên server.
  Muốn khóa không nằm trong JSON thì để trống hai ô này và chạy `DwsImageSync.exe set-secret --from-file C:\path\SecretKey.txt` trên server: khóa được mã hóa vào `s3-secret.dat`, chỉ máy đó đọc được.
- `ImageRoot`: ô **Root** của WCS-FTP-DWS (bắt buộc sửa).
- `ConnectionString`: DB WCS.
- `Devices`: tên thư mục IP thật → `DWSA1` / `DWSA2`. Mọi thư mục cùng cấp trong Root đều được coi là thiết bị.
- `Wms.Mode`: `Measurement` để gửi WSS. Để `None` thì kiện vẫn sang HIS nhưng WSS không nhận được và không gửi bù.
- `Archive.StaleTrackHours`: `24` sẽ chuyển ngay mọi kiện cũ hơn 24 giờ sang HIS; `0` để tắt.
- Ảnh cũ: `Upload.BackfillFromDate`, `BackfillWindow` (ví dụ `22:00-06:00`), `BackfillMaxMBps`.

Kiểm tra (không đổi dữ liệu): `C:\DwsImageSync\DwsImageSync.exe check`, tất cả phải `[OK]`.

### 3. Backup và sửa DB
```powershell
sqlcmd -S .\SQLEXPRESS -E -Q "BACKUP DATABASE [KV2_WCS] TO DISK = N'C:\Program Files\Microsoft SQL Server\MSSQL16.SQLEXPRESS\MSSQL\Backup\KV2_WCS_before_DwsImageSync.bak' WITH COPY_ONLY, INIT, CHECKSUM"
```
```powershell
sqlcmd -S .\SQLEXPRESS -d KV2_WCS -E -b -i C:\DwsImageSync\sql\01_DWS_IMAGE_SYNC.sql
```
```powershell
sqlcmd -S .\SQLEXPRESS -d KV2_WCS -E -b -i C:\DwsImageSync\sql\02_OPTIONAL_WCS_TRACK_INDEXES.sql
```
```powershell
sqlcmd -S .\SQLEXPRESS -d KV2_WCS -E -b -i C:\DwsImageSync\sql\03_SERVICE_PERMISSIONS.sql
```
- `01`: tạo bảng `DWS_IMAGE_SYNC` (bắt buộc). `02`: index `CREATE_TIME` cho hai bảng track (nên chạy). `03`: quyền SQL cho tài khoản chạy task, mặc định `NT AUTHORITY\SYSTEM`; bỏ qua nếu tài khoản đó đã là sysadmin.
- Chạy lại nhiều lần không sao. Câu `UPDATE`/`DELETE` tự gõ bằng `sqlcmd` cần thêm `-I`.

### 4. Tạo Task Scheduler
```powershell
C:\DwsImageSync\scripts\Install-Task.ps1
```
Task `DwsImageSync` chạy `DwsImageSync.exe console` bằng SYSTEM, không cần đăng nhập: tự chạy 1 phút sau khi bật máy, cứ 5 phút kiểm tra và chạy lại nếu đã thoát, chỉ một bản chạy, không giới hạn thời gian. Chạy bằng tài khoản khác: thêm `-Credential (Get-Credential)`. Gỡ: `scripts\Uninstall-Task.ps1`.

(Hoặc dùng Windows Service: `scripts\Install-Service.ps1`. Chỉ dùng một trong hai.)

### 5. Chạy và theo dõi log
```powershell
Start-ScheduledTask DwsImageSync
```
```powershell
Get-Content C:\DwsImageSync\DwsImageSync-$(Get-Date -Format yyyy-MM-dd).txt -Wait -Tail 50
```
- Mỗi ảnh: `UPLOAD` → `WMS` → `ARCHIVE`. Mỗi phút một dòng `SUMMARY` (hàng chờ, tốc độ, số file còn trên đĩa). Lỗi có `WARN` / `ERROR`.
- Hoặc mở `DwsImageSync.Monitor.exe` để xem bằng giao diện (xem mục [Theo dõi](#theo-dõi)).
- Trạng thái task: `Get-ScheduledTask DwsImageSync | Get-ScheduledTaskInfo`. Hàng chờ và lỗi trong DB: `sql\status.sql`.
- Dừng: `Disable-ScheduledTask DwsImageSync; Stop-ScheduledTask DwsImageSync`. Chỉ `Stop-ScheduledTask` thì task tự chạy lại sau tối đa 5 phút (trigger canh chừng). Không mất dữ liệu: ảnh chỉ bị xóa sau khi upload đã xác minh, chạy lại sẽ làm tiếp.
- Chạy lại: `Enable-ScheduledTask DwsImageSync; Start-ScheduledTask DwsImageSync`. Nút Dừng / Chạy trên cửa sổ theo dõi làm đúng hai việc này.
- Đổi config hoặc chép bản mới (giữ `appsettings.json`, và `s3-secret.dat` nếu có): đóng cửa sổ theo dõi (nó giữ khóa các file `.dll`), dừng task, sửa/chép, rồi chạy lại.
- Quay lại hoàn toàn: dừng task, khôi phục bản backup ở bước 3.

## Theo dõi

- **Cửa sổ theo dõi**: mở `C:\DwsImageSync\DwsImageSync.Monitor.exe` (tạo shortcut ra Desktop cho tiện). Cửa sổ dùng chung `appsettings.json`, tự làm mới mỗi 5 giây và chỉ đọc dữ liệu: đóng hay mở lúc nào cũng không ảnh hưởng việc upload ở task nền.
  - Trên cùng: **ĐANG CHẠY / ĐÃ DỪNG** (màu cam khi tiến trình còn chạy nhưng log ngừng ghi), cùng các ô số liệu: ảnh chờ xử lý, ảnh cũ chờ upload, chờ gửi WSS, lỗi, số ảnh đã upload / ghép được / gửi WSS trong hôm nay, lần upload gần nhất.
  - Tab **Ảnh gần đây**: 200 ảnh mới nhất, tìm được theo barcode hoặc tên file. Chuột phải vào một dòng để copy link S3. Tab **Lỗi / đang thử lại** và tab **Log hôm nay**.
  - Nút **Chạy / Dừng** điều khiển task `DwsImageSync`; cần mở cửa sổ bằng *Run as administrator*. Nút **Kiểm tra kết nối** chạy `DwsImageSync.exe check`.
  - Người mở cửa sổ phải có quyền đọc DB. Với `Integrated Security=True`, đó là tài khoản Windows đang đăng nhập, nên cần cấp thêm: `GRANT SELECT ON dbo.DWS_IMAGE_SYNC TO [MÁY\TênUser];` (tài khoản admin SQL thì không cần).
- Log: `DwsImageSync-yyyy-MM-dd.txt` cạnh `DwsImageSync.exe` (mỗi ngày một file, giữ `Log.RetentionDays` ngày; đổi chỗ bằng `Log.Folder`). Mỗi phút một dòng `SUMMARY`:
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
| `S3.AccessKey` / `S3.SecretKey` | "" | Khóa S3. Trống cả hai = đọc `S3.SecretFile` (mã hóa, tạo bằng `set-secret`) |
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

Ảnh mẫu DWS thật để trong `samples\DWS-Images\<IP>\<yyyy-MM-dd>\` (không commit vì chứa mã vận đơn thật); test `RealDwsSamples` và `Run-SimTest.ps1` đọc ở đây.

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
  "urls": ["https://s3-north1.viettelidc.com.vn/kv2-images-test/DWSA1/2026-12-18/..."] }
```

- `parcel_code` là mã WSS đã chọn ở API-1 (WCS ghi vào `WCS_TRACK.BARCODE`).
- Cân nặng / kích thước là giá trị thô của WCS (gram, mm), giống bản WCS cũ đã gửi.
- `weight`, `height`, `width`, `length` rỗng hoặc ≤ 0 được gửi là `1` (WSS từ chối giá trị 0: "height must larger than 0"). Trong WCS vẫn giữ giá trị gốc.
- `urls` gồm mọi ảnh đã upload của kiện đó; kiện có 2 ảnh sẽ được gửi 2 lần, lần sau có đủ 2 link.
- Thành công khi HTTP 2xx và (nếu body có `flag`) `flag = "1"`. Lỗi / timeout / flag khác 1 → thử lại theo backoff, ghi `LastError`.
- Không gửi: ảnh Unmatched/Corrupt, kiện NoRead (`Wms.SkipBarcodes`), ảnh backfill (trừ khi `Wms.SendBackfill`).
- `DwsImageSync.exe check` chỉ thử mở kết nối TCP tới WSS, không POST dữ liệu.
- Log request/response nằm trong `DwsImageSync-yyyy-MM-dd.txt`, nhãn `WMS`.
