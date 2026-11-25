using itexam_v2.Common.Enums;

namespace itexam_v2.Common.Models
{
    /// <summary>
    /// Lớp bọc kết quả chuẩn hóa dùng chung cho toàn bộ các phương thức ở tầng Service trả về cho Controller.
    /// </summary>
    /// <typeparam name="T">Kiểu dữ liệu trả về khi xử lý thành công.</typeparam>
    public class model_Result<T>
    {
        /// <summary>
        /// Trạng thái thực thi nghiệp vụ (True: Thành công, False: Thất bại).
        /// </summary>
        public bool IsSuccess { get; set; }

        /// <summary>
        /// Thông báo phản hồi cho người dùng hoặc log lỗi kỹ thuật.
        /// </summary>
        public string Message { get; set; }

        /// <summary>
        /// Dữ liệu trả về từ tầng Service.
        /// </summary>
        public T Data { get; set; }

        /// <summary>
        /// Trạng thái xác thực phiên đăng nhập (Mặc định là Valid nếu không có lỗi phiên).
        /// </summary>
        public SessionVerifyStatus VerifyStatus { get; set; } = SessionVerifyStatus.Valid;

        /// <summary>
        /// Khởi tạo kết quả thành công.
        /// </summary>
        public static model_Result<T> Success(T data, string message = "Thao tác thành công.")
        {
            return new model_Result<T>
            {
                IsSuccess = true,
                Data = data,
                Message = message,
                VerifyStatus = SessionVerifyStatus.Valid
            };
        }

        /// <summary>
        /// Khởi tạo kết quả thất bại do lỗi nghiệp vụ hoặc dữ liệu không hợp lệ.
        /// </summary>
        public static model_Result<T> Fail(string message, T data = default(T))
        {
            return new model_Result<T>
            {
                IsSuccess = false,
                Data = data,
                Message = message,
                VerifyStatus = SessionVerifyStatus.Valid
            };
        }

        /// <summary>
        /// Khởi tạo kết quả thất bại khi kiểm tra lại phiên đăng nhập (Session) không hợp lệ.
        /// </summary>
        public static model_Result<T> SessionFail(SessionVerifyStatus status, string message)
        {
            return new model_Result<T>
            {
                IsSuccess = false,
                Data = default(T),
                Message = message,
                VerifyStatus = status
            };
        }
    }
}