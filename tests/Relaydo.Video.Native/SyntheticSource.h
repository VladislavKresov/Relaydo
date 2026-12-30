// Included inside the isolated copy of DesktopSource by scripts/Test-Video.ps1.
    ComPtr<ID3D11Texture2D> synthetic;
    ComPtr<ID3D11RenderTargetView> fill;
    bool once = false;

    void syntheticSize() {
        wchar_t value[8]{};
        bool large = GetEnvironmentVariableW(L"RELAYDO_TEST_LARGE",value,8) && value[0] == L'1';
        once = GetEnvironmentVariableW(L"RELAYDO_TEST_STATIC",value,8) && value[0] == L'1';
        width = large ? 3440 : 1920;
        height = large ? 1440 : 1080;
    }

    void syntheticSetup(const D3D11_TEXTURE2D_DESC& desc) {
        check(device->CreateTexture2D(&desc,nullptr,&synthetic));
        check(device->CreateRenderTargetView(synthetic.Get(),nullptr,&fill));
        position.Visible = TRUE;
        position.Position = {LONG(width/2-64), LONG(height/2-64)};
        shape.Width = shape.Height = 128;
        shape.Type = DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR;
        shape.Pitch = shape.Width*4;
        wchar_t value[8]{};
        GetEnvironmentVariableW(L"RELAYDO_TEST_CURSOR",value,8);
        if (value[0] == L'1') position.Position = {-64,-64};
        if (value[0] == L'2') {
            shape.Type = DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME;
            shape.Pitch = shape.Width/8;
            shape.Height *= 2; // AND and XOR masks are both all ones.
        }
        if (value[0] == L'3') shape.Type = DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR;
        updateShape(shape.Height*shape.Pitch);
    }

    bool syntheticFrame() {
        if (once && valid) return false;
        static const float colors[][4] = {{1,0,0,1},{0,1,0,1},{0,0,1,1}};
        context->ClearRenderTargetView(fill.Get(),colors[(serial/10)%3]);
        context->CopyResource(original.Get(),synthetic.Get());
        return true;
    }
