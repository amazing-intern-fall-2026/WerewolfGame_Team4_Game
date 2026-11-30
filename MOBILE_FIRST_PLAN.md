# Kế hoạch chuyển Werewolf sang hướng mobile-first

## Mục tiêu

Thiết kế và hoàn thiện game để người chơi có thể vào phòng, chơi trọn một ván, giao tiếp, bỏ phiếu và xem kết quả trên điện thoại bằng thao tác chạm. Android và iOS là nền tảng phát hành chính; chuột, bàn phím và gamepad tiếp tục hữu ích khi phát triển hoặc chơi trên desktop.

**Giả định ban đầu:** lấy landscape làm hướng chơi chính vì gameplay và nhiều UI hiện theo tỷ lệ 16:9. UI vẫn phải tự thích ứng với màn hình dài, tai thỏ, thanh điều hướng và tablet. Chốt lại giả định này ở giai đoạn khảo sát trước khi làm lại UI hàng loạt.

## Hiện trạng nhìn thấy trong project

- Project dùng Unity `6000.6.0f1`, Input System `1.20.0`; Android và iOS đã được bật trong cấu hình build. Android đang đặt min SDK 26.
- Hướng màn hình hiện để Auto Rotation, độ phân giải mặc định 1920×1080. Nhiều UI runtime dùng Canvas reference 1600×900; một số dùng 1280×720 hoặc 1100×760.
- `Screen.safeArea` hiện được áp dụng ở phần communication, chưa phải quy tắc dùng chung cho các màn hình.
- Một số minigame đọc `Touchscreen.current` trực tiếp. `PrototypeControls` hỗ trợ bàn phím/gamepad; cần kiểm kê input trên từng scene đang được phát hành và gom về cách xử lý nhất quán.
- Build Settings đang có các scene menu, lobby, game, result và online gameplay. Cần kiểm tra toàn bộ luồng đang dùng, không chỉ một scene gameplay.

## Lộ trình

### 0. Chốt phạm vi và chuẩn thiết bị

- Liệt kê luồng người chơi từ mở game, tạo/tham gia phòng, chờ đủ người, vào trận, làm nhiệm vụ, dùng kỹ năng, họp/bỏ phiếu đến màn hình kết quả.
- Đánh dấu scene và nhóm chịu trách nhiệm cho từng bước; xác định scene nào là luồng chính và scene nào vẫn cần hỗ trợ.
- Chọn bộ thiết bị chuẩn gồm điện thoại Android cấu hình thấp/trung bình, iPhone màn hình nhỏ/lớn và ít nhất một tablet; ghi rõ tỷ lệ màn hình và vùng safe area.
- Thử nhanh landscape và portrait trên một vòng UI mẫu để xác nhận định hướng trước khi dựng lại toàn bộ giao diện.

**Đầu ra:** sơ đồ luồng, danh sách scene/UI cần sửa, bộ thiết bị và quyết định orientation.

### 1. Làm nền tảng mobile dùng chung

- Chuẩn hóa Player Settings cho Android/iOS: orientation, fullscreen, icon/app ID, phiên bản, quyền microphone và cách xin quyền runtime.
- Tạo quy tắc dùng chung cho safe area, Canvas Scaler, cỡ chữ và layout theo vùng co giãn; bỏ các giả định rằng mọi máy đều 1920×1080.
- Dùng Input System làm điểm vào thống nhất cho touch, chuột, bàn phím và gamepad. UI không phụ thuộc hover; gesture phải có dấu hiệu và phản hồi rõ ràng.
- Tạo bộ component/tokens dùng chung cho button, panel, danh sách, xác nhận/hủy và thông báo lỗi để các scene không tự đặt chuẩn riêng.

**Điều kiện hoàn thành:** một màn hình mẫu chạy được trên Android/iOS ở nhiều tỷ lệ, nội dung không bị che bởi tai thỏ/thanh hệ thống và tương tác chính thực hiện được bằng touch.

### 2. Chuyển gameplay và HUD sang touch-first

- Thử nghiệm điều khiển di chuyển phù hợp với map: joystick ảo hoặc chạm để di chuyển; chọn phương án sau usability test ngắn.
- Bổ sung thao tác chạm rõ ràng cho tương tác vật thể, chọn người chơi, xem bản đồ, mở nhiệm vụ, dùng kỹ năng và xác nhận mục tiêu.
- Sắp xếp lại HUD theo màn hình nhỏ: trạng thái ngày/đêm, timer, tiến độ nhiệm vụ, danh sách người chơi, action chính và phản hồi phải dễ đọc, không che vùng chơi.
- Thiết kế lại luồng họp/bỏ phiếu và kỹ năng với nút xác nhận/hủy rõ ràng, vùng chạm đủ rộng, trạng thái đã chọn/đã gửi/đang chờ hiển thị rõ.
- Giữ màn hình kết quả, tutorial và trạng thái loại khỏi trận dễ hiểu trên điện thoại.

**Điều kiện hoàn thành:** hoàn tất được một ván từ đầu đến cuối trên điện thoại, không cần chuột/bàn phím và không có bước quan trọng bị che hoặc khó bấm.

### 3. Hoàn thiện lobby, giao tiếp và minigame

- Làm lại menu, tạo/tham gia phòng, danh sách người chơi, ready state và lỗi kết nối cho màn hình hẹp.
- Thiết kế chat/voice cho touch; xử lý quyền microphone, trạng thái mic/loa, bàn phím ảo và safe area.
- Chốt bộ gesture cho từng minigame (tap, giữ, kéo hoặc vuốt), thêm hướng dẫn ngắn, phản hồi khi chạm và nút pause/restart phù hợp.
- Kiểm tra các popup, notebook, hướng dẫn nhiệm vụ và emote wheel để không chặn nút gameplay hoặc bị tràn nội dung.

**Điều kiện hoàn thành:** mọi scene đang bật trong Build Settings có thể dùng trên điện thoại, kể cả khi nhập chat, bật/tắt voice và khi minigame đang chạy.

### 4. Ổn định khi dùng mạng di động và khi app bị gián đoạn

- Kiểm tra chuyển Wi-Fi sang dữ liệu di động, mất mạng ngắn, reconnect, vào lại app sau khi chuyển nền/khóa màn hình và luồng chủ phòng rời trận.
- Bảo đảm UI phản ánh đúng trạng thái mạng, thao tác đang chờ và kết quả server; tránh gửi lặp vote hoặc kỹ năng khi người chơi chạm lại.
- Kiểm tra lifecycle của voice/chat và quyền hệ điều hành sau khi app resume.

**Điều kiện hoàn thành:** người chơi nhận được trạng thái rõ ràng sau gián đoạn và trận không rơi vào trạng thái UI lệch với server.

### 5. Tối ưu, QA và phát hành

- Đo thời gian tải, bộ nhớ, nhiệt/pin, khung hình và lưu lượng mạng trên bộ thiết bị đã chốt; tối ưu asset, hiệu ứng, âm thanh và cấp phát theo số liệu đo.
- Chạy checklist trên các tỷ lệ màn hình, safe area, cấu hình đồ họa, touch, voice, mạng yếu và đủ vai trò/pha trận.
- Chuẩn bị build Android để kiểm tra phân phối và build iOS để kiểm tra trên thiết bị; xác nhận ký build, quyền và trang thông tin cửa hàng trước khi phát hành.

**Điều kiện hoàn thành:** không còn lỗi chặn luồng chơi trên ma trận thiết bị đã chọn; mục tiêu FPS, thời gian tải và dung lượng được chốt sau khi có số đo baseline.

## Thứ tự ưu tiên

1. Chốt landscape/portrait, thiết bị mục tiêu và scene cần phát hành.
2. Xây safe area, layout responsive và input dùng chung.
3. Hoàn thiện một luồng gameplay đầy đủ trên điện thoại để làm chuẩn.
4. Áp dụng chuẩn đó cho lobby, các UI còn lại và toàn bộ minigame.
5. Xử lý network/lifecycle, tối ưu theo số đo và hoàn tất phát hành.

## Rủi ro cần theo dõi

- Có nhiều scene và UI được tạo runtime; sửa từng màn hình riêng dễ làm tiêu chuẩn touch/safe area bị lệch. Cần ưu tiên component dùng chung trước khi mở rộng.
- Android/iOS có nhiều tỷ lệ và cách hiển thị thanh hệ thống khác nhau. Không nên xác nhận layout chỉ bằng Unity Game View trên một độ phân giải.
- Voice và mạng di động phụ thuộc quyền hệ điều hành, trạng thái nền và chất lượng mạng; cần kiểm tra trên máy thật từ sớm.
- Chưa đặt con số FPS/dung lượng/tải vì chưa có thiết bị mục tiêu và baseline đo. Chốt các ngưỡng ở giai đoạn 0 và 5.
