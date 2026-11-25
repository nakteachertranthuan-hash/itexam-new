function CustomFetch(defaultConfig) {
    defaultConfig = defaultConfig || {};

    // 1. Merge cấu hình mặc định (Chuẩn ES5)
    this.defaultConfig = Object.assign({
        baseUrl: '',
        headers: {},
        srcScript: null, // Đường dẫn script (string hoặc array)
        isAsync: true, // Tải script đồng bộ hay không
        error: function (err, statusCode) {
            console.error('[Fetch Error ' + statusCode + ']:', err.message || err);
        }
    }, defaultConfig);

    if (defaultConfig.headers) {
        this.defaultConfig.headers = Object.assign({}, defaultConfig.headers);
    }

    // 2. Tự động kiểm tra và nạp script nếu có srcScript khi khởi tạo
    if (this.defaultConfig.srcScript) {
        this.loadScript(this.defaultConfig.srcScript, this.defaultConfig.isAsync);
    }
}

/**
 * Nạp Script động (Hỗ trợ 1 file chuỗi hoặc mảng nhiều file)
 */
CustomFetch.prototype.loadScript = function (src, isAsync, callback) {
    // Xử lý linh hoạt tham số khi người dùng không truyền isAsync mà truyền thẳng callback
    if (typeof isAsync === 'function') {
        callback = isAsync;
        isAsync = true;
    }
    if (isAsync === undefined) isAsync = true;

    if (!src) return;

    if (Array.isArray(src)) {
        var self = this;
        if (src.length === 0) {
            if (typeof callback === 'function') callback();
            return;
        }

        if (isAsync === false) {
            // NẠP TUẦN TỰ (Sequential): Xong file 1 mới nạp tiếp file 2 (An toàn cho jQuery/SignalR)
            var index = 0;
            function loadNext() {
                if (index < src.length) {
                    self.loadSingleScript(src[index], function () {
                        index++;
                        loadNext();
                    });
                } else {
                    if (typeof callback === 'function') callback();
                }
            }
            loadNext();
        } else {
            // NẠP SONG SONG (Parallel): Tải tất cả file cùng lúc để tối ưu tốc độ
            var loadedCount = 0;
            for (var i = 0; i < src.length; i++) {
                self.loadSingleScript(src[i], function () {
                    loadedCount++;
                    if (loadedCount === src.length && typeof callback === 'function') {
                        callback();
                    }
                });
            }
        }
    } else {
        this.loadSingleScript(src, callback);
    }
};

/**
 * Helper nạp 1 file script lẻ vào DOM
 */
CustomFetch.prototype.loadSingleScript = function (url, callback) {
    if (document.querySelector('script[src="' + url + '"]')) {
        if (typeof callback === 'function') callback();
        return;
    }

    var script = document.createElement('script');
    script.type = 'text/javascript';
    script.src = url;

    script.onload = function () {
        if (typeof callback === 'function') callback();
    };

    script.onerror = function () {
        console.error('❌ Lỗi không thể nạp tệp script:', url);
    };
    document.body.appendChild(script);
};

/**
 * Phương thức Request chính bằng Native Fetch (Dùng Promise ES5)
 */
CustomFetch.prototype.request = function (url, options) {
    var self = this;
    options = options || {};

    // Gộp options
    var mergedOptions = Object.assign({}, this.defaultConfig, options);
    mergedOptions.headers = Object.assign({}, this.defaultConfig.headers, options.headers || {});

    var beforeSend = mergedOptions.beforeSend;
    var success = mergedOptions.success;
    var error = mergedOptions.error;
    var complete = mergedOptions.complete;
    var baseUrl = mergedOptions.baseUrl;
    var srcScript = mergedOptions.srcScript;
    var isAsync = mergedOptions.isAsync;

    // Loại bỏ các thuộc tính custom trước khi truyền vào fetch native
    delete mergedOptions.beforeSend;
    delete mergedOptions.success;
    delete mergedOptions.error;
    delete mergedOptions.complete;
    delete mergedOptions.baseUrl;
    delete mergedOptions.srcScript;
    delete mergedOptions.isAsync;

    // Nối URL ES5 an toàn
    var fullUrl = baseUrl
        ? baseUrl.replace(/\/$/, '') + '/' + url.replace(/^\//, '')
        : url;

    // 1. BEFORE SEND
    if (typeof beforeSend === 'function') {
        if (beforeSend() === false) return Promise.resolve(null);
    }

    var nativeFetch = window.fetch || globalThis.fetch;
    var responseRef = null;

    return nativeFetch(fullUrl, mergedOptions)
        .then(function (response) {
            responseRef = response;
            var contentType = response.headers.get('content-type');
            if (contentType && contentType.indexOf('application/json') !== -1) {
                return response.json();
            } else {
                return response.text();
            }
        })
        .then(function (data) {
            if (!responseRef.ok) {
                var errorMsg = (typeof data === 'object' && data && data.message)
                    ? data.message
                    : ('HTTP Error ' + responseRef.status);
                var err = new Error(errorMsg);
                err.status = responseRef.status;
                err.data = data;
                throw err;
            }

            // 2. SUCCESS: Thực thi Callback thành công
            if (typeof success === 'function') {
                success(data, responseRef.statusText, responseRef);
            }

            // 3. TỰ ĐỘNG NẠP SCRIPT: Chạy sau khi HTML đã được đưa vào DOM thành công
            if (srcScript) {
                self.loadScript(srcScript, isAsync);
            }

            return data;
        })
        .catch(function (err) {
            // 4. ERROR
            var statusCode = responseRef ? responseRef.status : 'NETWORK_ERROR';
            if (typeof error === 'function') {
                error(err, statusCode, responseRef);
            }
            //throw err;
        })
        .then(function (data) {
            // 5. COMPLETE
            if (typeof complete === 'function') {
                complete(responseRef);
            }
            return data;
        }, function (err) {
            if (typeof complete === 'function') {
                complete(responseRef);
            }
            throw err;
        });
};

CustomFetch.prototype.get = function (url, options) {
    options = options || {};
    options.method = 'GET';
    return this.request(url, options);
};

CustomFetch.prototype.post = function (url, body, options) {
    options = options || {};
    options.method = 'POST';

    if (body) {
        if (typeof FormData !== 'undefined' && body instanceof FormData) {
            options.body = body;
        } else if (typeof body === 'object') {
            options.headers = Object.assign({ 'Content-Type': 'application/json' }, options.headers || {});
            options.body = JSON.stringify(body);
        } else {
            options.body = body;
        }
    }

    return this.request(url, options);
};

CustomFetch.prototype.put = function (url, body, options) {
    options = options || {};
    options.method = 'PUT';

    if (body) {
        if (typeof FormData !== 'undefined' && body instanceof FormData) {
            options.body = body;
        } else if (typeof body === 'object') {
            options.headers = Object.assign({ 'Content-Type': 'application/json' }, options.headers || {});
            options.body = JSON.stringify(body);
        } else {
            options.body = body;
        }
    }

    return this.request(url, options);
};

CustomFetch.prototype.delete = function (url, body, options) {
    if (typeof body === 'object' && (body.success || body.error || body.headers || body.srcScript)) {
        options = body;
        body = null;
    }

    options = options || {};
    options.method = 'DELETE';

    if (body) {
        if (typeof FormData !== 'undefined' && body instanceof FormData) {
            options.body = body;
        } else if (typeof body === 'object') {
            options.headers = Object.assign({ 'Content-Type': 'application/json' }, options.headers || {});
            options.body = JSON.stringify(body);
        } else {
            options.body = body;
        }
    }

    return this.request(url, options);
};