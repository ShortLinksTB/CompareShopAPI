# Bản đồ vô hiệu hóa offer, affiliate link và campaign

Phạm vi: đối chiếu mã nguồn `CompareShopAPI` trên nhánh `dev` tại thời điểm khảo sát và một số GET an toàn trên API dev ngày 2026-12-21. Đây là bản đồ hành vi kỹ thuật, không phân loại vai trò hay kết luận nghĩa vụ pháp lý của SoGia. Các tên trang Admin UI chưa thể xác nhận từ repository API này.

## Khả năng hiện có

| Khả năng | Có/Không/Một phần | Bằng chứng (file:dòng hoặc kết quả chạy trên dev) | Khoảng trống |
|---|---|---|---|
| Vô hiệu hóa offer | Có | `CompareShopAPI.Api/Admin/AdminEndpoints.cs:77-79` có `PATCH /admin/offers/{id}`; `CompareShopAPI.Application/Admin/AdminContracts.cs:377` kiểm tra quyền `OffersUpdate` và ghi thao tác qua `Write`; input cho phép đổi `IsActive`. `CompareShopAPI.Infrastructure/Catalog/EfAffiliateRedirectRepository.cs:11-18` chỉ trả offer active, không outlier, gắn với product/category/shop active. | Chưa xác nhận tên trang/nút Admin UI. Chưa đo thời gian từ cập nhật tới redirect bị chặn trên offer giả. |
| Vô hiệu hóa affiliate link đã tạo (URL `/go/{offerId}`) | Một phần | Chưa thấy CRUD để thu hồi một bản ghi affiliate link theo ID. Redirect dùng trạng thái offer/product/shop và banned item tại `CompareShopAPI.Infrastructure/Catalog/EfAffiliateRedirectRepository.cs:11-18`. Endpoint là `GET /api/v1/go/{offerId}` tại `CompareShopAPI.Api/Catalog/CatalogEndpoints.cs:60-86`. | Không có công tắc thu hồi riêng cho từng URL/link trong luồng redirect được thấy ở repo này. Lịch sử link AccessTrade không phải bằng chứng rằng URL upstream đã bị thu hồi. |
| Vô hiệu hóa affiliate network | Một phần | `CompareShopAPI.Api/Admin/AdminEndpoints.cs:35-42` có API quản lý affiliate platform; `AffiliateNetworkService.RequireNetwork` chỉ nhận network được tìm thấy/enabled (`CompareShopAPI.Application/Admin/AffiliateNetworkService.cs:111-115`). | Chưa xác định thao tác deactivate cụ thể, UI và quyền chính xác. Chặn tạo link/report mới qua network không chứng minh link đã phát hành ngừng hoạt động. |
| Vô hiệu hóa campaign | Một phần | Có thể liệt kê campaign và tạo link qua `GET /admin/affiliate-networks/{code}/campaigns` và `POST /admin/affiliate-networks/{code}/links` (`CompareShopAPI.Api/Admin/AffiliateNetworkEndpoints.cs:28-30`). | Không thấy API local để tắt campaign ở network hoặc thu hồi link campaign đã tạo. Cách link cũ hoạt động sau khi campaign dừng ở AccessTrade chưa được xác minh. |
| Vô hiệu hóa product | Có | `PUT /admin/products/{id}` cho phép cập nhật `IsActive`; `DELETE /admin/products/{id}` xóa product (`CompareShopAPI.Api/Admin/AdminEndpoints.cs:20-28`). Cả hai đi qua quyền `ProductsUpdate` hoặc `ProductsDelete` và audited write (`CompareShopAPI.Application/Admin/AdminContracts.cs:352-353`). | Chưa đo hiệu lực trên dữ liệu giả dev; chưa xác nhận trang Admin UI. Xóa có thể bị ràng buộc dữ liệu, nên deactivate là đường ít phá hủy hơn để kiểm chứng. |
| Banned item theo product/brand | Có | `POST /admin/compliance/bans` tạo ban và `DELETE /admin/compliance/bans/{id}` revoke (`CompareShopAPI.Api/Admin/AdminEndpoints.cs:129-136`). `BannedItemService` dùng `ComplianceManage` cho create/revoke (`CompareShopAPI.Application/Admin/BannedItemContracts.cs:46-74`). `BannedItemVisibility` lọc product/offer trong catalog và redirect repository kiểm tra active ban. | Chưa đo thời gian lan truyền trên dev. Banned item hỗ trợ target `Product` hoặc `Brand`, không phải một affiliate URL cụ thể. |

## Tác động tới public API và thời gian hiệu lực

- Redirect `/api/v1/go/{offerId}` đọc điều kiện active của offer, product, category, shop, country và active ban khi truy vấn; không có cache ứng dụng được thấy trong repository trên đường truy vấn này (`CompareShopAPI.Infrastructure/Catalog/EfAffiliateRedirectRepository.cs:11-18`). Response redirect đặt `Cache-Control: no-store` (`CompareShopAPI.Api/Catalog/CatalogEndpoints.cs:60-63`).
- Trang danh sách/tìm kiếm và chi tiết được phục vụ qua `GET /api/v1/products`, `GET /api/v1/search/suggestions`, `GET /api/v1/products/{slug}` và `GET /api/v1/products/{id}/offers` (`CompareShopAPI.Api/Catalog/CatalogEndpoints.cs:23-54`). Danh sách offer chỉ gồm trạng thái được phép hiển thị theo query catalog và bộ lọc ban. Không có sitemap endpoint/API trong repository được khảo sát; sitemap do UI hoặc hạ tầng tạo ra chưa được xác minh.
- Ở tầng API, GET dev ngày 2026-12-21 với `User-Agent: Mozilla/5.0` cho kết quả: `GET https://api-compareshop-dev.devivu.fun/health` → 200; `GET /api/v1/products?page=1&pageSize=1` → 200; `GET /api/v1/go/2147483647` → 404. Hai response API đầu có `cf-cache-status: DYNAMIC`; redirect 404 có `Cache-Control: no-store` và `cf-cache-status: DYNAMIC`. ID cực đại chỉ là ID không tồn tại, không chứng minh hiệu lực sau khi tắt offer.
- Chưa có phép đo đổi trạng thái trên offer giả. Vì vậy không thể kết luận số phút hiệu lực; code cho thấy redirect kiểm tra DB mỗi request và response không cache, nhưng thời gian commit/replica/proxy thực tế cần QC đo. Cache trình duyệt cho trang UI, CDN cho trang UI và sitemap chưa được xác minh; không suy rộng header của API sang các tầng đó.

## Dấu vết và yêu cầu gỡ

- Các thao tác admin thông thường dùng `Write`/`ExecuteAudited`, ghi actor (subject), action, resource, thời điểm và before/after đã redact vào `AdminAuditLogs`; endpoint đọc audit là `GET /admin/audit-logs` (`CompareShopAPI.Api/Admin/AdminEndpoints.cs:109`, `CompareShopAPI.Infrastructure/Admin/EfAdminData.cs:892-898`). Không thấy trường chuẩn riêng cho “người yêu cầu gỡ” hoặc kết quả xử lý từ bên yêu cầu trong luồng takedown.
- Banned item có reason, `CreatedBy`, `CreatedAtUtc`; khi revoke lưu `RevokedBy`, `RevokedAtUtc`, audit `revoke` và tạo outbox event (`CompareShopAPI.Domain/Admin/BannedItem.cs`; `CompareShopAPI.Infrastructure/Admin/EfBannedItemData.cs:81-114`). Đây là dấu vết thao tác nội bộ, không chứng minh xác thực nguồn yêu cầu bên ngoài.
- Có API nhận complaint ẩn danh `POST /api/v1/public/complaints`; nội dung được quản lý qua `/admin/complaints` theo README và `CompareShopAPI.Api/Complaints/ComplaintEndpoints.cs:12-60`. README nói service không có email sender. Không tìm thấy bằng chứng route UI `/khieu-nai`; sự tồn tại/cách nối của trang UI cần xác nhận ở repository UI. Complaint hiện có thể là kênh gửi nội dung nhưng chưa được chứng minh là quy trình takedown với SLA/acknowledgement tới người gửi.

## AccessTrade

- Adapter khai báo capability liệt kê campaign, tạo link và lấy report (`CompareShopAPI.Infrastructure/Admin/AccessTradeAdapter.cs:23`). Campaign response được map từ các trường id, name, approval, status, merchant và URL nếu upstream trả chúng (`:316-317`); API query lọc `approval` (`:154-169`). Đây là đọc dữ liệu upstream, không phải thao tác disable.
- Khi tạo link, API gửi `campaign_id` cùng URLs và UTM/sub fields (`CompareShopAPI.Infrastructure/Admin/AccessTradeAdapter.cs:172-177`). Lịch sử nội bộ lưu campaign ID/name và người tạo (các trường của `AffiliateNetworkLink`; endpoint export ở `CompareShopAPI.Api/Admin/AffiliateNetworkEndpoints.cs:49-52`).
- Chưa xác minh phản hồi thực tế AccessTrade có status/merchant ổn định hoặc campaign đã dừng sẽ làm link cũ thế nào. Chưa đọc credential/token. Không có căn cứ để khẳng định AccessTrade có/không hỗ trợ thu hồi link.

## Nhận định vận hành và khoảng trống kỹ thuật

**Kết luận hiện tại:** chưa thể đưa ra thời gian “gỡ khẩn cấp” theo phút vì chưa chạy thao tác thay đổi trên dữ liệu giả dev. Từ mã nguồn, một admin có quyền có thể đổi offer thành inactive hoặc tạo banned item; redirect có truy vấn điều kiện ở mỗi request và trả `no-store`. Đây là đường khả dụng để QC đo, không phải cam kết SLA.

Khoảng trống kỹ thuật, xếp theo tác động vận hành:

1. **Cao:** chưa có bằng chứng thao tác thu hồi một affiliate URL/campaign cụ thể làm URL đã phát hành dừng hoạt động; cần xác định với AccessTrade và owner trước khi chọn hành vi.
2. **Cao:** chưa đo được thời gian vô hiệu hóa offer/banned item end-to-end trên dev; thiếu số liệu commit tới redirect/catalog và kiểm tra cache từ phía client/CDN.
3. **Trung bình:** chưa xác nhận trang Admin UI, quyền theo vai trò thực tế, và đường đi từ yêu cầu ngoài vào complaint/admin.
4. **Trung bình:** chưa có trường/dấu vết rõ ràng nối yêu cầu ngoài, người yêu cầu, quyết định nội bộ và kết quả phản hồi; luật sư/owner cần quyết định quy trình và dữ liệu cần lưu.
5. **Thấp:** chưa xác minh sitemap và cache của UI/CDN; cần khảo sát repo UI và cấu hình ingress/CDN.

## Đề xuất bước tiếp

- QC dùng offer/product giả có tiền tố `qc-GOOD-56-`, đổi offer sang inactive qua Admin, gọi `/api/v1/go/{offerId}` trước/sau và ghi UTC timestamp; kiểm thêm catalog/search và ban giả nếu có dữ liệu phù hợp. Không dùng offer thật. Nếu không tạo được dữ liệu giả qua giao diện/quyền hiện có, ghi mục đó “chưa kiểm”.
- Owner xác nhận trang Admin UI, người được phép nhận/xử lý yêu cầu, dữ liệu cần ghi và cách phản hồi; luật sư/owner quyết định yêu cầu nghiệp vụ trước khi phát triển quy trình hoặc tự động hóa.
- Sau khi có quyết định, có thể khảo sát riêng việc thu hồi campaign/link upstream, điều phối takedown và kiểm tra sitemap/CDN. Đây là lựa chọn cần quyết định của owner và, với nghĩa vụ/diễn giải luật, luật sư; tài liệu này không triển khai lựa chọn nào.
