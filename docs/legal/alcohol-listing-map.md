## Phạm vi và cách đọc kết quả

Khảo sát mã nguồn `dev` của CompareShopAPI và CompareShopUI cùng API công khai của dev vào ngày 2026-12-21. Không truy cập DB, endpoint admin hay dữ liệu nội bộ. Đây là ảnh chụp những gì endpoint công khai trả về và những gì mã nguồn thể hiện; không phải kiểm kê toàn bộ DB, không kết luận SoGia có/không có quảng cáo rượu bia hay tuân thủ pháp luật. Nội dung pháp lý và vị trí cảnh báo cần luật sư xác nhận.

## 1. Sản phẩm trên dev

Gọi `GET https://api-compareshop-dev.devivu.fun/api/v1/categories?country=VN` với User-Agent trình duyệt: HTTP 200, trả đúng một category `qc-std-category` (id `4076`), không có `beer-alcohol` hay category con nào trong danh mục công khai.

Gọi `GET https://api-compareshop-dev.devivu.fun/api/v1/products?page=1&pageSize=100&categoryId=4076&country=VN`: HTTP 200, `totalItems: 0`. API hiện không cung cấp `beer-alcohol`, vì vậy số sản phẩm bia/rượu và 10 tên mẫu có thể xác nhận qua API công khai là **0 / không có mẫu**. Đây là số lượng nhìn thấy qua public catalog, không chứng minh rằng DB không chứa bản ghi ngoài phạm vi lọc public. Root `/` trả HTTP 404; API host vẫn được xác nhận đúng bởi các endpoint `/api/v1/...` trả HTTP 200.

Không thể tính phân bố ABV cho tập `beer-alcohol` từ public API: không có sản phẩm nào được trả về để phân loại. Kết quả tạm theo các nhóm dưới 5,5 / 5,5 đến dưới 15 / từ 15 trở lên / không xác định lần lượt là **0 / 0 / 0 / 0 sản phẩm quan sát được**; đây không phải bằng chứng sản phẩm được xác định là 0% ABV. Độ tin cậy cao cho phản hồi endpoint tại thời điểm khảo sát, thấp cho suy luận về trạng thái DB đầy đủ.

## 2. ABV và ingestion BHX

`CompareShopAPI.Domain/Catalog/CatalogModels.cs` khai báo `Product` có `Name`, `Description`, `SpecificationGroups`; không có thuộc tính ABV riêng. Product detail DTO trả về `SpecificationGroups` (`CompareShopAPI.Application/Catalog/CatalogContracts.cs`). Offer DTO có dictionary `Specifications`, nên spec có thể mang nội dung dạng văn bản, nhưng không có trường chuẩn hóa nồng độ.

`CompareShopAPI.Workers/Ingestion/BhxPlaywrightCatalogReader.cs:13` cố định nguồn vào `https://www.bachhoaxanh.com/bia`; `:109-125` đọc toàn bộ card `[data-product-code]` trên trang, lấy SKU, tên, giá và href rồi tạo `ScrapedOffer`. Trong đoạn trích này không thấy từ khóa/loại hàng hóa hoặc ABV được kiểm tra; `ScrapedOffer.IsValid` chỉ kiểm tra cấu trúc, URL, giá và thông số chung (`CompareShopAPI.Domain/Ingestion/IngestionModels.cs:148-151`). Do đó có thể kết luận bộ lọc code không loại sản phẩm dựa trên tên/ABV tại bước đọc card. Không thể kết luận crawler thực tế đã nhập rượu mạnh, vang, sake hay đồ uống khác nếu không có dữ liệu runtime; danh sách tên phù hợp từ public API hiện có là **không có**.

## 3. Vị trí hiển thị và chuyển hướng

- API công khai có list/search sản phẩm, product detail, danh mục và `/go/{offerId}` (`CompareShopAPI.Api/Catalog/CatalogEndpoints.cs:18-60`). Product list/detail có thể mang tên, ảnh, mô tả, spec và offer/giá theo DTO; offer có giá gốc, ảnh, spec và URL. Không có ABV field chuẩn hóa.
- Redirect `/api/v1/go/{offerId}` thực hiện chuyển tiếp affiliate. Không có dữ liệu public để kiểm tra link thuộc sản phẩm bia; endpoint cũng không tự cho biết đó là nội dung quảng cáo theo phân loại pháp lý.
- Trong checkout CompareShopUI, `src/App.tsx` có route trang chủ, danh mục, search và product detail; `ProductCard` hiển thị tên, ảnh, giá và CTA xem giá. Checkout này dùng `src/mockData.ts` (sản phẩm mẫu) và không thể dùng làm bằng chứng về dữ liệu dev đang phục vụ. Không tìm thấy URL `/go/{offerId}` hoặc cấu hình kết nối API trong checkout UI được khảo sát.
- Không thấy sitemap/robots hoặc cơ chế SEO sitemap trong file của checkout UI. Chưa xác minh được sitemap trên host dev.
- Blog có route và component hiển thị nội dung trong UI source; không thấy quy tắc lọc theo danh mục bia/rượu. Chưa có dữ liệu public để xác định bài viết nào nhắc/hiển thị sản phẩm thuộc nhóm này.

Kết luận về quảng bá hình ảnh/nội dung khuyến mãi: source UI mock có ảnh sản phẩm, nhãn “Giá tốt”, giá và giá ưu đãi ở một số card/offer; đây chỉ là giao diện mẫu. API trả ảnh, giá gốc và offer spec nhưng không trả trường promotion text riêng trong DTO public đã rà soát. Không có mẫu beer-alcohol dev để xác nhận nội dung thực tế.

## 4. Cổng tuổi, cảnh báo và nhãn

Không tìm thấy luồng cổng xác nhận tuổi, cảnh báo rượu/bia hoặc nhãn ABV trong `src/App.tsx` và các component/type liên quan của checkout CompareShopUI. Đây là quan sát trên checkout mã nguồn, không phải kiểm tra trình duyệt trên UI dev; UI checkout hiện là mock và không phải bằng chứng tuyệt đối về deployment. Không viết câu cảnh báo pháp lý trong tài liệu này.

## 5. Lựa chọn kỹ thuật để owner và luật sư cân nhắc

Các ước lượng dưới đây là sơ bộ, chưa bao gồm quyết định pháp lý, migration/deploy và kiểm thử UX:

| Lựa chọn | Công sức tương đối | Ảnh hưởng / lưu ý |
| --- | --- | --- |
| Ẩn sản phẩm có ABV từ 15 độ trở lên hoặc ABV chưa xác định | Trung bình; cần định nghĩa nguồn ABV, parser/kiểm duyệt và rule lọc dùng chung | Có thể ẩn nhầm sản phẩm hoặc để lọt cách ghi ABV không chuẩn; không thể áp dụng tin cậy nếu hiện chỉ suy đoán từ tên |
| Thêm trường ABV có cấu trúc, nguồn và trạng thái xác minh | Trung bình đến cao; schema, nhập liệu, admin/API và backfill | Cho phép phân loại minh bạch hơn; dữ liệu cũ phải để chưa xác định cho đến khi được xác minh |
| Cổng tuổi | Trung bình; UI state, lưu lựa chọn, kiểm tra đường vào và accessibility | Tạo thêm bước cho người dùng; không thay thế phân loại sản phẩm hoặc xác nhận pháp lý |
| Feature flag tắt toàn bộ nhóm | Thấp đến trung bình nếu category được quản lý bằng flag; cần xác định phạm vi ở API/UI/index/search | Có thể rút nhóm nhanh khi cần; cần tránh còn đường truy cập qua detail/search/direct URL |
| Nhãn/notice theo nhóm hoặc ABV | Trung bình; phụ thuộc trường ABV và vị trí hiển thị đồng nhất | Chỉ triển khai sau khi luật sư duyệt chính xác nội dung và vị trí; tài liệu này không đề xuất câu chữ |

Chưa chọn phương án và chưa triển khai thay đổi nào. Cần luật sư xác nhận cách phân loại affiliate và yêu cầu nội dung/vị trí cảnh báo trước khi quyết định rule sản phẩm.

## Bằng chứng mã nguồn

- API routes: `CompareShopAPI.Api/Catalog/CatalogEndpoints.cs:18-60`.
- Product/spec/offer model: `CompareShopAPI.Domain/Catalog/CatalogModels.cs`; DTO: `CompareShopAPI.Application/Catalog/CatalogContracts.cs:9-14`.
- BHX category path và extraction: `CompareShopAPI.Workers/Ingestion/BhxPlaywrightCatalogReader.cs:13,36-54,109-125`.
- Generic scraped offer validation: `CompareShopAPI.Domain/Ingestion/IngestionModels.cs:148-151`.
- UI routes/card: `CompareShopUI/src/App.tsx`; mẫu dữ liệu: `CompareShopUI/src/mockData.ts`; product type: `CompareShopUI/src/types.ts`.
