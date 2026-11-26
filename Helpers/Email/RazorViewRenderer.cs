using System;
using System.IO;
using System.Web.Mvc;

namespace itexam_v2.Helpers.Email
{
    /// <summary>
    /// Kết xuất một Razor View (.cshtml) thành chuỗi HTML để gửi làm nội dung email.
    /// </summary>
    public static class RazorViewRenderer
    {
        public static string RenderViewToString(ControllerContext controllerContext, string viewPath, object model)
        {
            if (controllerContext == null) throw new ArgumentNullException(nameof(controllerContext));
            if (string.IsNullOrWhiteSpace(viewPath)) throw new ArgumentException("Đường dẫn view không được rỗng.", nameof(viewPath));

            var viewData = new ViewDataDictionary(model);
            var tempData = new TempDataDictionary();

            using (var sw = new StringWriter())
            {
                ViewEngineResult viewResult = ViewEngines.Engines.FindPartialView(controllerContext, viewPath);
                if (viewResult == null || viewResult.View == null)
                {
                    throw new FileNotFoundException("Không tìm thấy email view: " + viewPath, viewPath);
                }

                var viewContext = new ViewContext(controllerContext, viewResult.View, viewData, tempData, sw);
                viewResult.View.Render(viewContext, sw);
                viewResult.ViewEngine.ReleaseView(controllerContext, viewResult.View);
                return sw.ToString();
            }
        }
    }
}
